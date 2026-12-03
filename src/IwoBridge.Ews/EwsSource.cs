using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Exchange.WebServices.Data;
using IwoBridge.Core.Collections;
using IwoBridge.Core.Reading;
using IwoBridge.Core.Sync;
using IwoBridge.Core.Time;
using IwoBridge.Ews.Mapping;
using TimeWindow = IwoBridge.Core.Time.TimeWindow;
using Task = System.Threading.Tasks.Task;

namespace IwoBridge.Ews
{
    /// <summary>
    /// Исходный календарь на сервере Exchange по EWS — только чтение. Идентификатор события — iCalendar UID (у события,
    /// созданного в Outlook, это тот же глобальный идентификатор встречи, что видит и источник «Outlook»).
    ///
    /// Чтение в два шага, как у очистки: сначала лёгкий перечень всех событий (без раскрытия серий) и границы серий —
    /// чтобы отобрать пересекающие период и запрошенные; затем полные данные только отобранных (описание, правило,
    /// исключения, имена вложений) — пачками, вместе с изменёнными повторениями пачки одним запросом. Содержимое
    /// вложений — по запросу, только для того, что копируется, одним запросом на событие.
    /// Элемент, который не прочитался, делает чтение неполным: по неполному чтению копии не удаляются.
    /// </summary>
    public sealed class EwsSource : ISourceCalendar
    {
        private const int BindBatch = 50;

        private static readonly SearchFilter NotBridgeCopy = new SearchFilter.Not(new SearchFilter.Exists(BridgeExtendedProperties.SourceId));

        private static readonly PropertySet BriefProperties = new PropertySet(
            BasePropertySet.IdOnly, AppointmentSchema.Start, AppointmentSchema.End, AppointmentSchema.AppointmentType, AppointmentSchema.ICalUid);

        private static readonly PropertySet FullProperties = new PropertySet(
            BasePropertySet.IdOnly,
            ItemSchema.Subject,
            ItemSchema.Body,
            ItemSchema.Attachments,
            ItemSchema.Sensitivity,
            ItemSchema.Categories,
            AppointmentSchema.Location,
            AppointmentSchema.Start,
            AppointmentSchema.End,
            AppointmentSchema.IsAllDayEvent,
            AppointmentSchema.LegacyFreeBusyStatus,
            AppointmentSchema.Recurrence,
            AppointmentSchema.ModifiedOccurrences,
            AppointmentSchema.DeletedOccurrences,
            ItemSchema.HasAttachments,
            MapiProperties.RtfCompressed)
        {
            RequestedBodyType = BodyType.Text,
        };

        private static readonly PropertySet OccurrenceProperties = new PropertySet(
            BasePropertySet.IdOnly,
            ItemSchema.Subject,
            ItemSchema.Body,
            ItemSchema.Sensitivity,
            ItemSchema.Categories,
            AppointmentSchema.Location,
            ItemSchema.Attachments,
            ItemSchema.HasAttachments,
            MapiProperties.RtfCompressed)
        {
            RequestedBodyType = BodyType.Text,
        };

        private readonly EwsChannel _channel;
        private readonly FolderId _calendar;
        private readonly FolderId _mailboxCalendar;
        private readonly EwsCalendarGateway _gateway;
        private readonly SearchFilter? _filter;
        private readonly object _sync = new object();
        private Dictionary<string, string> _itemIdBySource = new Dictionary<string, string>(StringComparer.Ordinal);
        private Dictionary<string, Dictionary<long, string>> _occurrenceIds =
            new Dictionary<string, Dictionary<long, string>>(StringComparer.Ordinal);
        private readonly AttachmentCache _fileCache = new AttachmentCache();
        private IReadOnlyDictionary<string, CategoryColor>? _mailboxColors;
        private bool _mailboxColorsRead;

        /// <param name="includeBridgeCopies">Читать и копии моста — только для проверки записанного (живые тесты).</param>
        internal EwsSource(string label, EwsChannel channel, FolderId calendar, EwsCalendarGateway gateway, bool includeBridgeCopies = false, FolderId? mailboxCalendar = null)
        {
            Label = label;
            _channel = channel;
            _calendar = calendar;
            _mailboxCalendar = mailboxCalendar ?? calendar;
            _gateway = gateway;

            // Копии, сделанные этой программой (источник сам чей-то приёмник), не читаются: при встречной настройке
            // иначе копировались бы копии копий.
            _filter = includeBridgeCopies ? null : NotBridgeCopy;
        }

        public string Label { get; }

        public async Task<SourceRead> ReadAsync(
            DateTime windowStartUtc,
            DateTime windowEndUtc,
            IReadOnlyCollection<string> referencedSourceIds,
            IProgress<int>? progress,
            CancellationToken cancellationToken)
        {
            var referenced = new HashSet<string>(referencedSourceIds ?? Array.Empty<string>(), StringComparer.Ordinal);
            ClearAttachmentCache();

            (List<Brief> all, bool listed) = await ListAsync(cancellationToken).ConfigureAwait(false);
            string[] masters = all.Where(b => b.IsMaster).Select(b => b.ItemId).ToArray();
            IReadOnlyDictionary<string, RecurrenceInfo> series = await _gateway.LoadAsync(masters, cancellationToken).ConfigureAwait(false);

            Brief[] chosen = all.Where(b =>
            {
                if (referenced.Contains(b.SourceId))
                {
                    return true;
                }

                DateTime spanEnd = b.End;
                if (b.IsMaster)
                {
                    spanEnd = series.TryGetValue(b.ItemId, out RecurrenceInfo? info) && info.LastStartUtc.HasValue
                        ? info.LastStartUtc.Value + (b.End - b.Start)
                        : DateTime.MaxValue;
                }

                return TimeWindow.Overlaps(b.Start, spanEnd, windowStartUtc, windowEndUtc);
            }).ToArray();

            var items = new List<SourceItem>(chosen.Length);
            var ids = new Dictionary<string, string>(StringComparer.Ordinal);
            var occIds = new Dictionary<string, Dictionary<long, string>>(StringComparer.Ordinal);
            int unreadable = 0;
            string? firstFailure = null;
            foreach (IReadOnlyList<Brief> batch in Batching.Chunk(chosen, BindBatch))
            {
                (IReadOnlyList<Mapped?> read, string? failure) = await ReadFullAsync(batch, series, cancellationToken).ConfigureAwait(false);
                firstFailure ??= failure;
                for (int i = 0; i < batch.Count; i++)
                {
                    if (read[i] is Mapped mapped)
                    {
                        items.Add(mapped.Item);
                        ids[mapped.Item.SourceId] = batch[i].ItemId;
                        if (mapped.OccurrenceIds.Count > 0)
                        {
                            var inner = new Dictionary<long, string>();
                            foreach ((long ticks, string id) in mapped.OccurrenceIds)
                            {
                                inner[ticks] = id;
                            }

                            occIds[mapped.Item.SourceId] = inner;
                        }
                    }
                    else
                    {
                        unreadable++;
                    }
                }

                progress?.Report(items.Count);
            }

            lock (_sync)
            {
                _itemIdBySource = ids;
                _occurrenceIds = occIds;
            }

            string? incomplete = !listed
                ? "Календарь источника менялся во время чтения — часть событий могла не попасть в перечень."
                : unreadable > 0 ? "Не прочитано событий источника: " + unreadable + "."
                : firstFailure != null ? "Exchange вернул несогласованный ответ чтения." : null;
            if (incomplete != null && firstFailure != null)
            {
                incomplete += " Первое — " + firstFailure;
            }

            return new SourceRead(items, incomplete, categoryColors: await ReadMailboxColorsAsync(cancellationToken).ConfigureAwait(false));
        }

        public Task<IReadOnlyList<AttachmentContent>> LoadAttachmentsAsync(SourceItem item, CancellationToken cancellationToken)
        {
            if (item is null)
            {
                throw new ArgumentNullException(nameof(item));
            }

            string? itemId;
            lock (_sync)
            {
                _itemIdBySource.TryGetValue(item.SourceId, out itemId);
            }

            if (itemId is null)
            {
                throw new InvalidOperationException("Событие источника не найдено среди прочитанных — постройте предпросмотр заново.");
            }

            return LoadFilesByItemIdAsync(itemId, cancellationToken);
        }

        public Task<IReadOnlyList<AttachmentContent>> LoadOccurrenceAttachmentsAsync(
            SourceItem item, SourceException occurrence, CancellationToken cancellationToken)
        {
            if (item is null)
            {
                throw new ArgumentNullException(nameof(item));
            }

            if (occurrence is null)
            {
                throw new ArgumentNullException(nameof(occurrence));
            }

            string? itemId = null;
            lock (_sync)
            {
                if (_occurrenceIds.TryGetValue(item.SourceId, out Dictionary<long, string>? inner))
                {
                    inner.TryGetValue(occurrence.OriginalStartUtc.Ticks, out itemId);
                }
            }

            if (itemId is null)
            {
                return Task.FromResult<IReadOnlyList<AttachmentContent>>(Array.Empty<AttachmentContent>());
            }

            return LoadFilesByItemIdAsync(itemId, cancellationToken);
        }

        private Task<IReadOnlyList<AttachmentContent>> LoadFilesByItemIdAsync(string itemId, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            lock (_sync)
            {
                if (_fileCache.Take(itemId) is IReadOnlyList<AttachmentContent> cached)
                {
                    return Task.FromResult(cached);
                }
            }

            // Байты для записи нужны один раз, кешировать заново после сетевого чтения незачем.
            return _channel.RunAsync<IReadOnlyList<AttachmentContent>>(
                service =>
                {
                    Item source = Item.Bind(service, new ItemId(itemId), new PropertySet(BasePropertySet.IdOnly, ItemSchema.Attachments));
                    return ContentsOf(service, source.Attachments);
                },
                cancellationToken);
        }

        internal void ClearAttachmentCache()
        {
            lock (_sync)
            {
                _fileCache.Clear();
            }
        }

        private async Task<(List<Brief> Items, bool Complete)> ListAsync(CancellationToken cancellationToken)
        {
            (IReadOnlyList<Item> found, bool complete) = await EwsPaging
                .FindAllAsync(_channel, _calendar, _filter, BriefProperties, cancellationToken)
                .ConfigureAwait(false);
            var all = new List<Brief>(found.Count);
            foreach (Appointment a in found.OfType<Appointment>())
            {
                if (a.TryGetProperty(AppointmentSchema.Start, out DateTime start) && a.TryGetProperty(AppointmentSchema.End, out DateTime end))
                {
                    a.TryGetProperty(AppointmentSchema.AppointmentType, out AppointmentType type);
                    string sourceId = a.TryGetProperty(AppointmentSchema.ICalUid, out string uid) && !string.IsNullOrEmpty(uid) ? uid : a.Id.UniqueId;
                    all.Add(new Brief(a.Id.UniqueId, sourceId, type == AppointmentType.RecurringMaster, TimeMapper.ToUtc(start), TimeMapper.ToUtc(end)));
                }
                else
                {
                    // Событие с непрочитанными датами не должно выглядеть удалённым из источника.
                    complete = false;
                }
            }

            return (all, complete);
        }

        /// <summary>
        /// Полные данные пачки: события одним запросом, затем все изменённые повторения пачки — тоже одним (а не запросом
        /// на повторение). Сбой запроса целиком повторяет канал; элемент, который сервер не отдал, — неполное чтение.
        /// </summary>
        private Task<(IReadOnlyList<Mapped?> Items, string? FirstFailure)> ReadFullAsync(
            IReadOnlyList<Brief> batch, IReadOnlyDictionary<string, RecurrenceInfo> series, CancellationToken cancellationToken)
        {
            return _channel.RunAsync<(IReadOnlyList<Mapped?>, string?)>(
                service =>
                {
                    ServiceResponseCollection<GetItemResponse> responses = service.BindToItems(batch.Select(b => new ItemId(b.ItemId)), FullProperties);
                    EwsErrorMapper.RequireStoreAvailable(responses);
                    var appointments = new Appointment?[batch.Count];
                    string? firstFailure = responses.Count == batch.Count ? null : "EWS вернул неполный ответ GetItem.";
                    for (int i = 0; i < batch.Count && i < responses.Count; i++)
                    {
                        GetItemResponse response = responses[i];
                        if (response.Result == ServiceResult.Success && response.Item is Appointment appointment
                            && string.Equals(appointment.Id.UniqueId, batch[i].ItemId, StringComparison.Ordinal))
                        {
                            appointments[i] = appointment;
                        }
                        else
                        {
                            firstFailure ??= response.Result == ServiceResult.Success
                                ? "GetItem не подтвердил идентификатор события." : "EWS GetItem: " + response.ErrorCode + ".";
                        }
                    }

                    IReadOnlyDictionary<string, Appointment> occurrences = BindModifiedOccurrences(service, batch, appointments);
                    var result = new Mapped?[batch.Count];
                    for (int i = 0; i < batch.Count; i++)
                    {
                        if (appointments[i] is Appointment appointment)
                        {
                            try
                            {
                                result[i] = Map(batch[i], appointment, series, occurrences, service);
                            }
#pragma warning disable CA1031 // Непереносимое событие делает чтение неполным, но не обрывает его.
                            catch (Exception ex) when (!(ex is OperationCanceledException) && !EwsErrorMapper.IsStoreFailure(ex))
#pragma warning restore CA1031
                            {
                                firstFailure ??= ex.Message.Length <= 500 ? ex.Message : ex.Message.Substring(0, 500);
                            }
                        }
                    }

                    return (result, firstFailure);
                },
                cancellationToken);
        }

        private static IReadOnlyDictionary<string, Appointment> BindModifiedOccurrences(
            ExchangeService service, IReadOnlyList<Brief> batch, IReadOnlyList<Appointment?> appointments)
        {
            var ids = new List<ItemId>();
            for (int i = 0; i < batch.Count; i++)
            {
                if (batch[i].IsMaster && appointments[i] is Appointment master
                    && master.TryGetProperty(AppointmentSchema.ModifiedOccurrences, out OccurrenceInfoCollection modified) && modified != null)
                {
                    ids.AddRange(modified.Select(o => o.ItemId));
                }
            }

            var found = new Dictionary<string, Appointment>(StringComparer.Ordinal);
            foreach (IReadOnlyList<ItemId> chunk in Batching.Chunk(ids, BindBatch))
            {
                var responses = service.BindToItems(chunk, OccurrenceProperties);
                EwsErrorMapper.RequireStoreAvailable(responses);
                foreach (GetItemResponse response in responses)
                {
                    if (response.Result == ServiceResult.Success && response.Item is Appointment occurrence)
                    {
                        found[occurrence.Id.UniqueId] = occurrence;
                    }
                }
            }

            return found;
        }

        private Mapped Map(
            Brief brief,
            Appointment a,
            IReadOnlyDictionary<string, RecurrenceInfo> series,
            IReadOnlyDictionary<string, Appointment> occurrences,
            ExchangeService service)
        {
            a.TryGetProperty(ItemSchema.Subject, out string subject);
            a.TryGetProperty(AppointmentSchema.Location, out string location);
            string body = a.TryGetProperty(ItemSchema.Body, out MessageBody messageBody) ? messageBody?.Text ?? string.Empty : string.Empty;
            a.TryGetProperty(AppointmentSchema.IsAllDayEvent, out bool allDay);
            a.TryGetProperty(AppointmentSchema.LegacyFreeBusyStatus, out LegacyFreeBusyStatus busy);
            a.TryGetProperty(ItemSchema.Sensitivity, out Sensitivity sensitivity);
            IReadOnlyList<string> categories = Categories(a);
            List<SyncAttachment> attachments = ReadFileMetadata(service, a);
            byte[]? rtf = a.TryGetProperty(MapiProperties.RtfCompressed, out byte[] masterRtf) ? masterRtf : null;

            RecurrenceRule? rule = null;
            DateTime? seriesEnd = null;
            var exceptions = new List<SourceException>();
            if (brief.IsMaster)
            {
                if (!a.TryGetProperty(AppointmentSchema.Recurrence, out Recurrence recurrence) || recurrence == null)
                {
                    throw new InvalidOperationException("Exchange не вернул правило серии; одиночное событие вместо неё не создаётся.");
                }

                rule = EwsRecurrenceMapper.FromEws(recurrence);
                if (series.TryGetValue(brief.ItemId, out RecurrenceInfo? info) && info.LastStartUtc.HasValue && recurrence.HasEnd)
                {
                    seriesEnd = info.LastStartUtc.Value + (brief.End - brief.Start);
                }

                if (a.TryGetProperty(AppointmentSchema.DeletedOccurrences, out DeletedOccurrenceInfoCollection deleted) && deleted != null)
                {
                    exceptions.AddRange(deleted.Select(d => new SourceException(TimeMapper.ToUtc(d.OriginalStart), true)));
                }

                var occKeys = new List<(long Ticks, string Id)>();
                if (a.TryGetProperty(AppointmentSchema.ModifiedOccurrences, out OccurrenceInfoCollection modified) && modified != null)
                {
                    foreach (OccurrenceInfo occurrence in modified)
                    {
                        // Повторение, которого сервер не отдал, — событие не прочитано целиком (а не серия без исключения).
                        if (!occurrences.TryGetValue(occurrence.ItemId.UniqueId, out Appointment? changed))
                        {
                            throw new InvalidOperationException("Изменённое повторение серии не прочиталось.");
                        }

                        changed.TryGetProperty(ItemSchema.Subject, out string s);
                        changed.TryGetProperty(AppointmentSchema.Location, out string l);
                        changed.TryGetProperty(ItemSchema.Sensitivity, out Sensitivity occurrenceSensitivity);
                        string b = changed.TryGetProperty(ItemSchema.Body, out MessageBody mb) ? mb?.Text ?? string.Empty : string.Empty;
                        byte[]? occurrenceRtf = changed.TryGetProperty(MapiProperties.RtfCompressed, out byte[] occRtf) ? occRtf : null;
                        if (occurrenceRtf != null && rtf != null && occurrenceRtf.SequenceEqual(rtf))
                        {
                            occurrenceRtf = null;
                        }

                        List<SyncAttachment> occAtt = ReadFileMetadata(service, changed);

                        DateTime originalUtc = TimeMapper.ToUtc(occurrence.OriginalStart);
                        occKeys.Add((originalUtc.Ticks, occurrence.ItemId.UniqueId));
                        exceptions.Add(new SourceException(
                            originalUtc, false, TimeMapper.ToUtc(occurrence.Start), TimeMapper.ToUtc(occurrence.End), s, l, b,
                            isPrivate: occurrenceSensitivity == Sensitivity.Private || occurrenceSensitivity == Sensitivity.Confidential,
                            categories: EventCategories.OfOccurrence(Categories(changed), categories),
                            rtfCompressed: occurrenceRtf,
                            attachments: occAtt, bodyIsHtml: mb?.BodyType == BodyType.HTML));
                    }
                }

                return Finish(exceptions, occKeys);
            }

            return Finish(exceptions, Array.Empty<(long, string)>());

            Mapped Finish(List<SourceException> list, IReadOnlyList<(long Ticks, string Id)> keys)
            {
                var mappedItem = new SourceItem(
                    brief.SourceId, subject, location, body, brief.Start, brief.End, allDay,
                    EwsFieldMapper.FromEws(busy), EwsFieldMapper.FromEws(sensitivity), rule, seriesEnd, list, attachments, rtf, categories,
                    bodyIsHtml: messageBody?.BodyType == BodyType.HTML);
                return new Mapped(mappedItem, keys);
            }
        }

        /// <summary>
        /// Категории события — названия (EWS отдаёт их с Exchange 2007). Цветов здесь нет: они в списке категорий ящика,
        /// а его Exchange 2007 по EWS не отдаёт.
        /// </summary>
        private static IReadOnlyList<string> Categories(Appointment appointment) =>
            appointment.TryGetProperty(ItemSchema.Categories, out StringList categories) && categories != null
                ? EventCategories.Normalize(categories)
                : Array.Empty<string>();

        /// <summary>Для обычного файла достаточно метаданных, если сервер их отдал. Неполный набор не выдаётся за пустой.</summary>
        private List<SyncAttachment> ReadFileMetadata(ExchangeService service, Appointment item)
        {
            item.TryGetProperty(ItemSchema.Attachments, out AttachmentCollection files);
            if ((files == null || files.Count == 0) && item.TryGetProperty(ItemSchema.HasAttachments, out bool has) && has)
            {
                // Exchange 2007 иногда не отдаёт коллекцию в пакетном GetItem, особенно для вхождения серии.
                files = Item.Bind(service, item.Id, new PropertySet(BasePropertySet.IdOnly, ItemSchema.Attachments)).Attachments;
                if (files.Count == 0)
                {
                    throw new InvalidOperationException("Exchange сообщает о вложениях, но не вернул их список.");
                }
            }

            var metadata = new List<SyncAttachment>(files?.Count ?? 0);
            if (files == null)
            {
                return metadata;
            }

            foreach (Attachment attachment in files)
            {
                if (attachment is FileAttachment file && !string.IsNullOrWhiteSpace(file.Name))
                {
                    long length = LengthOf(file);
                    if (length > 0)
                    {
                        metadata.Add(new SyncAttachment(file.Name, length));
                        continue;
                    }
                }

                IReadOnlyList<AttachmentContent> contents = ContentsOf(service, files);
                RememberFiles(item.Id.UniqueId, contents);
                return Meta(contents);
            }

            return metadata;
        }


        /// <summary>
        /// Файлы и вложенные элементы (письма/события) как .eml через MimeContent — так EWS 2007 отдаёт то, что Outlook
        /// сохраняет SaveAsFile у olEmbeddedItem. OLE-поток, если он FileAttachment, уже в файлах.
        /// </summary>
        internal static IReadOnlyList<AttachmentContent> ContentsOf(ExchangeService service, AttachmentCollection? attachments)
        {
            if (attachments == null || attachments.Count == 0)
            {
                return Array.Empty<AttachmentContent>();
            }

            // Сохраняем порядок источника. Обычные файлы читаем пакетом, а MIME запрашиваем только для вложенных элементов.
            Attachment[] ordered = attachments.ToArray();
            var result = new AttachmentContent[ordered.Length];
            ReadGroup(false, Array.Empty<PropertyDefinitionBase>());
            ReadGroup(true, new PropertyDefinitionBase[] { ItemSchema.MimeContent });
            return result;

            void ReadGroup(bool embedded, PropertyDefinitionBase[] properties)
            {
                int[] indexes = Enumerable.Range(0, ordered.Length)
                    .Where(i => (ordered[i] is ItemAttachment) == embedded).ToArray();
                if (indexes.Length == 0)
                {
                    return;
                }

                Attachment[] requested = indexes.Select(i => ordered[i]).ToArray();
                string[] ids = requested.Select(file => file.Id).ToArray(); // SDK может заполнить те же объекты из ответа.
                ServiceResponseCollection<GetAttachmentResponse> responses = service.GetAttachments(requested, null, properties);
                EwsErrorMapper.RequireStoreAvailable(responses);

                if (responses.Count != requested.Length)
                {
                    throw new InvalidOperationException("Exchange вернул не все вложения события.");
                }

                for (int i = 0; i < responses.Count; i++)
                {
                    GetAttachmentResponse response = responses[i];
                    Attachment? received = response.Attachment;
                    if (response.Result != ServiceResult.Success || received == null
                        || string.IsNullOrEmpty(ids[i]) || !string.Equals(received.Id, ids[i], StringComparison.Ordinal))
                    {
                        throw new InvalidOperationException("Exchange не подтвердил чтение вложения: " + response.ErrorCode + ".");
                    }

                    result[indexes[i]] = received switch
                    {
                        FileAttachment file when !embedded && file.Content != null => new AttachmentContent(file.Name, file.Content, file.ContentId),
                        ItemAttachment item when embedded && item.Item?.MimeContent?.Content is byte[] mime && mime.Length > 0 =>
                            new AttachmentContent(ItemFileName(item), mime, item.ContentId),
                        _ => throw new InvalidOperationException("Exchange не вернул содержимое вложения. Событие не прочитано целиком."),
                    };
                }
            }
        }

        private static string ItemFileName(ItemAttachment item)
        {
            string name = (item.Name ?? string.Empty).Trim();
            if (name.Length == 0)
            {
                name = "вложение";
            }

            if (!name.EndsWith(".eml", StringComparison.OrdinalIgnoreCase)
                && !name.EndsWith(".msg", StringComparison.OrdinalIgnoreCase))
            {
                name += ".eml";
            }

            return name;
        }

        private async Task<IReadOnlyDictionary<string, CategoryColor>?> ReadMailboxColorsAsync(CancellationToken cancellationToken)
        {
            lock (_sync)
            {
                if (_mailboxColorsRead)
                {
                    return _mailboxColors;
                }
            }

            IReadOnlyDictionary<string, CategoryColor>? colors = await _channel.RunAsync<IReadOnlyDictionary<string, CategoryColor>?>(
                service =>
                {
                    try
                    {
                        var properties = new PropertySet(
                            BasePropertySet.IdOnly, ItemSchema.ItemClass, ItemSchema.Subject, MapiProperties.RoamingXml);
                        IReadOnlyDictionary<string, CategoryColor>? parsed = ColorsIn(service, _calendar, properties);
                        if (parsed != null)
                        {
                            return parsed;
                        }

                        if (!ReferenceEquals(_calendar, _mailboxCalendar))
                        {
                            return ColorsIn(service, _mailboxCalendar, properties);
                        }
                    }
#pragma warning disable CA1031 // Нет цветов — только подсказка, но явный лимит Store должен остановить запись.
                    catch (Exception ex) when (!(ex is OperationCanceledException)
                        && EwsErrorMapper.MapException(ex) != IwoBridge.Core.Errors.OperationErrorKind.StoreResourceLimit)
#pragma warning restore CA1031
                    {
                    }

                    return null;
                },
                cancellationToken).ConfigureAwait(false);

            lock (_sync)
            {
                _mailboxColors = colors;
                _mailboxColorsRead = true;
            }

            return colors;
        }


        private static IReadOnlyDictionary<string, CategoryColor>? ColorsIn(ExchangeService service, FolderId folder, PropertySet properties)
        {
            FindItemsResults<Item> found;
            try
            {
                var view = new ItemView(100) { Traversal = ItemTraversal.Associated, PropertySet = properties };
                found = service.FindItems(folder, view);
            }
#pragma warning disable CA1031
            catch (Exception ex) when (!(ex is OperationCanceledException)
                && EwsErrorMapper.MapException(ex) != IwoBridge.Core.Errors.OperationErrorKind.StoreResourceLimit)
#pragma warning restore CA1031
            {
                return null;
            }

            foreach (Item item in found.Items)
            {
                string className = item.TryGetProperty(ItemSchema.ItemClass, out string cls) ? cls ?? string.Empty : string.Empty;
                if (className.IndexOf("CategoryList", StringComparison.OrdinalIgnoreCase) < 0)
                {
                    continue;
                }

                if (item.TryGetProperty(MapiProperties.RoamingXml, out byte[] xml) && xml != null && xml.Length > 0)
                {
                    IReadOnlyDictionary<string, CategoryColor> parsed = EventCategories.FromListXml(xml);
                    if (parsed.Count > 0)
                    {
                        return parsed;
                    }
                }
            }

            return null;
        }

        private static List<SyncAttachment> Meta(IReadOnlyList<AttachmentContent> contents)
        {
            var result = new List<SyncAttachment>(contents.Count);
            foreach (AttachmentContent file in contents)
            {
                result.Add(new SyncAttachment(file.Name, file.Content.Length, MapiRtf.Fingerprint(file.Content)));
            }

            return result;
        }

        private void RememberFiles(string? cacheKey, IReadOnlyList<AttachmentContent> contents)
        {
            if (string.IsNullOrEmpty(cacheKey))
            {
                return;
            }

            lock (_sync)
            {
                _fileCache.Remember(cacheKey!, contents);
            }
        }

        private static long LengthOf(FileAttachment file)
        {
            try
            {
                return file.Size > 0 ? file.Size : 0;
            }
#pragma warning disable CA1031
            catch (Exception)
#pragma warning restore CA1031
            {
                return 0;
            }
        }

        private sealed class Mapped
        {
            public Mapped(SourceItem item, IReadOnlyList<(long Ticks, string Id)> occurrenceIds)
            {
                Item = item;
                OccurrenceIds = occurrenceIds;
            }

            public SourceItem Item { get; }

            public IReadOnlyList<(long Ticks, string Id)> OccurrenceIds { get; }
        }

        private sealed class Brief
        {
            public Brief(string itemId, string sourceId, bool isMaster, DateTime start, DateTime end)
            {
                ItemId = itemId;
                SourceId = sourceId;
                IsMaster = isMaster;
                Start = start;
                End = end;
            }

            public string ItemId { get; }

            public string SourceId { get; }

            public bool IsMaster { get; }

            public DateTime Start { get; }

            public DateTime End { get; }
        }
    }
}
