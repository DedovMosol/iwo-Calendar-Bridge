using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Exchange.WebServices.Data;
using IwoBridge.Core.Errors;
using IwoBridge.Core.Model;
using IwoBridge.Core.Reading;
using IwoBridge.Core.Sync;
using IwoBridge.Core.Time;
using IwoBridge.Ews.Mapping;
using Task = System.Threading.Tasks.Task;
using TimeWindow = IwoBridge.Core.Time.TimeWindow;

namespace IwoBridge.Ews
{
    /// <summary>
    /// Календарь-приёмник по EWS со стороны копирования.
    ///  - Копии опознаются только по метке <c>IwoBridgeSourceId</c>; события без метки этот класс не видит и не меняет.
    ///  - Копия: простое событие (без приглашений участникам, без напоминания), метка источника и отпечаток —
    ///    расширенные свойства самой копии, записываются тем же запросом, что и содержимое.
    ///  - Серия — настоящей серией: правило, затем исключения (удалённые и изменённые повторения) — их сервер находит по
    /// исходному началу. Изменение серии — пересоздание (смена правила иначе оставила бы «чужие» исключения).
    ///  - Вложения — файлами копии.
    ///  - Запись — в поясе календаря приёмника (<see cref="Transport.CalendarZones"/>), чтение — в UTC.
    /// </summary>
    public sealed class EwsCopyTarget : ICopyTarget
    {
        private static readonly PropertySet ListProperties = new PropertySet(
            BasePropertySet.IdOnly,
            ItemSchema.Subject,
            AppointmentSchema.Start,
            AppointmentSchema.End,
            AppointmentSchema.AppointmentType,
            BridgeExtendedProperties.SourceId,
            BridgeExtendedProperties.ContentHash,
            BridgeExtendedProperties.SourceFolder);

        /// <summary>Тот же потолок, что у <see cref="EwsCalendarGateway"/>: иначе CalendarView молча обрезает ответ.</summary>
        private const int OccurrenceViewLimit = 1000;

        private readonly EwsChannel _read;
        private readonly EwsChannel _write;
        private readonly FolderId _calendar;
        private readonly EwsCalendarGateway _gateway;
        private readonly TimeZoneInfo _calendarZone;
        private readonly TargetTimeZone _writeZone;

        internal EwsCopyTarget(EwsChannel read, EwsChannel write, FolderId calendar, EwsCalendarGateway gateway, TimeZoneInfo calendarZone)
        {
            _read = read;
            _write = write;
            _calendar = calendar;
            _gateway = gateway;
            _calendarZone = calendarZone;
            _writeZone = TargetTimeZone.FromOffset(calendarZone.BaseUtcOffset);
        }

        public async Task<IReadOnlyList<BridgeCopy>> ReadCopiesAsync(CancellationToken cancellationToken)
        {
            var found = new List<(string Id, string SourceId, bool IsMaster, DateTime Start, DateTime End, string? Hash, string? Subject)>();
            IReadOnlyList<Appointment> copies = await ListAsync(new SearchFilter.SearchFilterCollection(LogicalOperator.And,
                new SearchFilter.Exists(BridgeExtendedProperties.SourceId),
                new SearchFilter.Not(new SearchFilter.Exists(BridgeExtendedProperties.SourceFolder))), cancellationToken).ConfigureAwait(false);
            foreach (Appointment appointment in copies)
            {
                if (appointment.TryGetProperty(BridgeExtendedProperties.SourceId, out object source) && source is string sourceId && sourceId.Length > 0
                    && appointment.TryGetProperty(AppointmentSchema.Start, out DateTime start)
                    && appointment.TryGetProperty(AppointmentSchema.End, out DateTime end))
                {
                    appointment.TryGetProperty(AppointmentSchema.AppointmentType, out AppointmentType type);
                    string? hash = appointment.TryGetProperty(BridgeExtendedProperties.ContentHash, out object h) ? h as string : null;
                    appointment.TryGetProperty(ItemSchema.Subject, out string subject);
                    found.Add((appointment.Id.UniqueId, sourceId, type == AppointmentType.RecurringMaster, TimeMapper.ToUtc(start), TimeMapper.ToUtc(end), hash, subject));
                }
            }

            // Охват серии — до последнего повторения: данные серии дочитывает шлюз (тот же запрос, что при очистке, DRY).
            string[] masters = found.Where(f => f.IsMaster).Select(f => f.Id).ToArray();
            IReadOnlyDictionary<string, RecurrenceInfo> series = await _gateway.LoadAsync(masters, cancellationToken).ConfigureAwait(false);

            return found.Select(f =>
            {
                DateTime spanEnd = f.End;
                if (f.IsMaster)
                {
                    spanEnd = series.TryGetValue(f.Id, out RecurrenceInfo? info) && info.LastStartUtc.HasValue
                        ? info.LastStartUtc.Value + (f.End - f.Start)
                        : DateTime.MaxValue;
                }

                return new BridgeCopy(f.Id, f.SourceId, f.IsMaster ? ItemKind.RecurringMaster : ItemKind.Single, f.Start, spanEnd, f.Hash, f.Subject);
            }).ToArray();
        }

        public async Task<IReadOnlyList<OwnEvent>> ReadOwnEventsAsync(DateTime windowStartUtc, DateTime windowEndUtc, CancellationToken cancellationToken)
        {
            // Без метки моста: события человека. Серии — все (их первое повторение может быть задолго до периода).
            IReadOnlyList<Appointment> own = await ListAsync(new SearchFilter.SearchFilterCollection(LogicalOperator.Or,
                new SearchFilter.Not(new SearchFilter.Exists(BridgeExtendedProperties.SourceId)),
                new SearchFilter.Exists(BridgeExtendedProperties.SourceFolder)), cancellationToken).ConfigureAwait(false);
            var result = new List<OwnEvent>();
            foreach (Appointment appointment in own)
            {
                if (!appointment.TryGetProperty(AppointmentSchema.Start, out DateTime start) || !appointment.TryGetProperty(AppointmentSchema.End, out DateTime end))
                {
                    continue;
                }

                appointment.TryGetProperty(AppointmentSchema.AppointmentType, out AppointmentType type);
                appointment.TryGetProperty(ItemSchema.Subject, out string subject);
                bool series = type == AppointmentType.RecurringMaster;
                DateTime startUtc = TimeMapper.ToUtc(start), endUtc = TimeMapper.ToUtc(end);
                if (series || TimeWindow.Overlaps(startUtc, endUtc, windowStartUtc, windowEndUtc))
                {
                    result.Add(new OwnEvent(subject, startUtc, endUtc, series ? ItemKind.RecurringMaster : ItemKind.Single));
                }
            }

            return result;
        }

        /// <summary>
        /// Все элементы календаря под фильтром, без раскрытия серий (одно место для копий и своих событий). Неполный
        /// перечень — отказ: пропущенная копия выглядела бы отсутствующей, и появился бы дубль.
        /// </summary>
        private async Task<IReadOnlyList<Appointment>> ListAsync(SearchFilter filter, CancellationToken cancellationToken)
        {
            (IReadOnlyList<Item> found, bool complete) = await EwsPaging
                .FindAllAsync(_read, _calendar, filter, ListProperties, cancellationToken)
                .ConfigureAwait(false);
            if (!complete)
            {
                throw new InvalidOperationException(
                    "Календарь приёмника менялся во время чтения, и перечень событий не сошёлся. Повторите копирование чуть позже.");
            }

            return found.OfType<Appointment>().ToArray();
        }

        /// <summary>
        /// Копия либо записана целиком, либо её нет. Шаги — отдельными запросами: событие с отпечатком «не дописано»,
        /// вложения по одному (крупные вложения не складываются в один запрос сверх предела сервера), исключения серии,
        /// настоящий отпечаток последним. Сбой на любом шаге после создания — созданное удаляется. Не удалилось (связь
        /// пропала) — у копии остаётся отпечаток «не дописано», и следующий запуск её перезапишет.
        /// </summary>
        public async Task<IReadOnlyList<string>> CreateAsync(
            SourceItem item,
            IReadOnlyList<AttachmentContent> attachments,
            DateTime windowStartUtc,
            IReadOnlyDictionary<long, IReadOnlyList<AttachmentContent>> occurrenceAttachments,
            CancellationToken cancellationToken)
        {
            if (item is null)
            {
                throw new ArgumentNullException(nameof(item));
            }

            if (occurrenceAttachments is null)
            {
                throw new ArgumentNullException(nameof(occurrenceAttachments));
            }

            RecurrenceClip.Write? clip = OperationStep.Run("EWS: расчёт правила серии", () => RecurrenceClip.ForWrite(item, windowStartUtc, _writeZone));
            RequirePreservableBody(item.Body, item.RtfCompressed, item.BodyIsHtml);
            foreach (SourceException exception in item.Exceptions)
            {
                if (!exception.IsDeleted && (clip == null || RecurrenceClip.IncludesException(clip, exception, _writeZone)))
                {
                    RequirePreservableBody(exception.DescriptionForWrite(item), exception.RtfCompressed, exception.BodyIsHtml);
                }
            }

            ItemId id = await _write.RunOnceNonIdempotentAsync(
                service =>
                {
                    var appointment = new Appointment(service);
                    OperationStep.Run("EWS: подготовка полей новой копии", () => Fill(appointment, item, BridgeCopy.IncompleteStamp, clip));
                    OperationStep.Run("EWS CreateItem: создание копии", () => appointment.Save(_calendar, SendInvitationsMode.SendToNone));
                    return appointment.Id;
                },
                cancellationToken).ConfigureAwait(false);

            IReadOnlyList<string> remarks;
            try
            {
                await AddAttachmentsAsync(id, attachments, cancellationToken).ConfigureAwait(false);
                await WriteBodyAsync(id, item.Body, item.RtfCompressed, item.BodyIsHtml, cancellationToken).ConfigureAwait(false);
                remarks = item.Recurrence != null && item.Exceptions.Count > 0
                    ? await OperationStep.RunAsync("EWS: запись исключений серии",
                        () => ApplyExceptionsAsync(id, item, clip, occurrenceAttachments, cancellationToken)).ConfigureAwait(false)
                    : Array.Empty<string>();
            }
            catch (Exception)
            {
                await DiscardAsync(id).ConfigureAwait(false);
                throw;
            }

            // Потеря ответа на последнюю метку не означает, что она не записалась. Содержимое уже сохранено:
            // не удаляем ни эту копию, ни прежнюю. Новый предпросмотр сверит фактическую метку.
            await StampAsync(id, item.ContentHash, cancellationToken).ConfigureAwait(false);
            return remarks;
        }

        /// <summary>Удалить только что созданную копию; сбой запроса или закрытие канала не подменяют основную ошибку.</summary>
        private async Task DiscardAsync(ItemId id)
        {
            try
            {
                await _write.RunAsync(service => RequireDeleted(service.DeleteItems(
                    new[] { id }, DeleteMode.HardDelete, SendCancellationsMode.SendToNone, AffectedTaskOccurrence.AllOccurrences)),
                    CancellationToken.None).ConfigureAwait(false);
            }
#pragma warning disable CA1031 // При неудаче остаётся метка «не дописано». Новый предпросмотр перечитает копию.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                System.Diagnostics.Trace.TraceWarning("Откат недописанной копии EWS: " + ex.GetType().Name);
            }
        }

        public async Task<IReadOnlyList<string>> UpdateAsync(
            string copyItemId,
            SourceItem item,
            IReadOnlyList<AttachmentContent> attachments,
            DateTime windowStartUtc,
            IReadOnlyDictionary<long, IReadOnlyList<AttachmentContent>> occurrenceAttachments,
            CancellationToken cancellationToken)
        {
            if (item is null)
            {
                throw new ArgumentNullException(nameof(item));
            }

            if (item.Recurrence != null)
            {
                // Серия переписывается целиком: новая копия (правило, исключения, вложения), затем удаление прежней. В таком
                // порядке сбой создания оставляет прежнюю копию, а сбой удаления — две копии, лишнюю уберёт следующий запуск.
                IReadOnlyList<string> remarks = await CreateAsync(item, attachments, windowStartUtc, occurrenceAttachments, cancellationToken).ConfigureAwait(false);
                await DeleteAsync(copyItemId, cancellationToken).ConfigureAwait(false);
                return remarks;
            }

            RequirePreservableBody(item.Body, item.RtfCompressed, item.BodyIsHtml);

            // Сначала содержимое с отпечатком «не дописано», настоящий отпечаток — последним запросом: прервётся посередине
            // (вложения пишутся отдельно) — отпечаток не совпадёт ни с одним событием, и следующий запуск перезапишет копию.
            // Пустая строка не годится: EWS не записывает пустое значение свойства (проверено вживую).
            var id = new ItemId(copyItemId);
            await _write.RunAsync(
                service =>
                {
                    Appointment appointment = OperationStep.Run("EWS GetItem: чтение копии перед обновлением",
                        () => Appointment.Bind(service, id, new PropertySet(BasePropertySet.IdOnly, ItemSchema.Attachments,
                            BridgeExtendedProperties.SourceId)));
                    if (!appointment.TryGetProperty(BridgeExtendedProperties.SourceId, out string sourceId)
                        || !string.Equals(sourceId, item.SourceId, StringComparison.Ordinal))
                    {
                        throw new InvalidOperationException("Exchange не подтвердил метку копии. Постройте новый предпросмотр.");
                    }

                    OperationStep.Run("EWS: подготовка полей обновляемой копии", () =>
                    {
                        appointment.Attachments.Clear();
                        Fill(appointment, item, BridgeCopy.IncompleteStamp, clip: null);
                    });
                    OperationStep.Run("EWS UpdateItem: обновление полей копии и удаление прежних вложений",
                        () => appointment.Update(ConflictResolutionMode.AlwaysOverwrite, SendInvitationsOrCancellationsMode.SendToNone));
                },
                cancellationToken).ConfigureAwait(false);

            await AddAttachmentsAsync(id, attachments, cancellationToken).ConfigureAwait(false);
            await WriteBodyAsync(id, item.Body, item.RtfCompressed, item.BodyIsHtml, cancellationToken).ConfigureAwait(false);
            await StampAsync(id, item.ContentHash, cancellationToken).ConfigureAwait(false);
            return Array.Empty<string>();
        }

        public Task DeleteAsync(string copyItemId, CancellationToken cancellationToken)
        {
            if (string.IsNullOrEmpty(copyItemId))
            {
                throw new ArgumentException("Нужен идентификатор копии.", nameof(copyItemId));
            }

            // В «Удалённые», без отмен участникам, одним запросом. Уже удалённая копия — не ошибка: цель достигнута.
            return _write.RunAsync(
                service => RequireDeleted(service.DeleteItems(
                    new[] { new ItemId(copyItemId) }, DeleteMode.MoveToDeletedItems, SendCancellationsMode.SendToNone, AffectedTaskOccurrence.AllOccurrences)),
                cancellationToken);
        }

        /// <summary>
        /// DeleteItems сообщает ошибки в ответе, а не исключением. Элемента уже нет — цель достигнута; другая ошибка —
        /// отказ (иначе удаление считалось бы сделанным). Код сервера сохраняется в исключении: временные ошибки
        /// (ящик переносится, сервер занят) повторяются, отказ в доступе останавливает пакет, как у остальных запросов.
        /// </summary>
        private static void RequireDeleted(ServiceResponseCollection<ServiceResponse> responses)
        {
            foreach (ServiceResponse response in responses)
            {
                if (response.Result == ServiceResult.Error
                    && response.ErrorCode != ServiceError.ErrorItemNotFound
                    && response.ErrorCode != ServiceError.ErrorCalendarOccurrenceIsDeletedFromRecurrence)
                {
                    throw EwsErrorMapper.ItemError(response);
                }
            }
        }

        /// <summary>Вложения — по одному на запрос: размер запроса ограничен сервером (у Exchange 2007 — несколько МБ).</summary>
        private async Task AddAttachmentsAsync(ItemId id, IReadOnlyList<AttachmentContent> attachments, CancellationToken cancellationToken)
        {
            foreach (AttachmentContent attachment in attachments)
            {
                await _write.RunOnceNonIdempotentAsync(
                    service =>
                    {
                        Appointment appointment = OperationStep.Run("EWS GetItem: чтение копии перед добавлением вложения",
                            () => Appointment.Bind(service, id, new PropertySet(BasePropertySet.IdOnly)));
                        OperationStep.Run("EWS: подготовка вложения", () =>
                        {
                            FileAttachment file = appointment.Attachments.AddFileAttachment(attachment.Name, attachment.Content);
                            if (attachment.ContentId != null)
                            {
                                file.ContentId = attachment.ContentId; // картинка внутри описания (ссылка cid:)
                            }
                        });

                        OperationStep.Run("EWS CreateAttachment: запись вложения (" + attachment.Content.Length + " Б)",
                            () => appointment.Update(ConflictResolutionMode.AlwaysOverwrite, SendInvitationsOrCancellationsMode.SendToNone));
                        return true;
                    },
                    cancellationToken).ConfigureAwait(false);
            }
        }

        /// <summary>Настоящий отпечаток — последним шагом записи: до него копия считается недописанной.</summary>
        private Task StampAsync(ItemId id, string contentHash, CancellationToken cancellationToken)
        {
            return _write.RunAsync(
                service =>
                {
                    Appointment stamp = OperationStep.Run("EWS GetItem: чтение копии перед записью отпечатка",
                        () => Appointment.Bind(service, id, new PropertySet(BasePropertySet.IdOnly)));
                    OperationStep.Run("EWS UpdateItem: запись итогового отпечатка", () =>
                    {
                        stamp.SetExtendedProperty(BridgeExtendedProperties.ContentHash, contentHash);
                        stamp.Update(ConflictResolutionMode.AlwaysOverwrite, SendInvitationsOrCancellationsMode.SendToNone);
                    });
                },
                cancellationToken);
        }

        /// <summary>Тело пишется после вложений. Пустой текст при наличии RTF не пишем: Exchange 2007 затирает оформление.</summary>
        private Task WriteBodyAsync(ItemId id, string? body, byte[]? rtfCompressed, bool bodyIsHtml, CancellationToken cancellationToken)
        {
            if (body is null && rtfCompressed is null)
            {
                return Task.CompletedTask;
            }

            return _write.RunAsync(
                service =>
                {
                    Appointment appointment = OperationStep.Run("EWS GetItem: чтение копии перед записью описания",
                        () => Appointment.Bind(service, id, new PropertySet(BasePropertySet.IdOnly)));
                    OperationStep.Run("EWS: подготовка описания", () => ApplyBody(appointment, body, rtfCompressed, bodyIsHtml));
                    string format = rtfCompressed == null ? "без RTF" : "RTF " + rtfCompressed.Length + " Б";
                    OperationStep.Run("EWS UpdateItem: запись описания (" + format + ")",
                        () => appointment.Update(ConflictResolutionMode.AlwaysOverwrite, SendInvitationsOrCancellationsMode.SendToNone));
                },
                cancellationToken);
        }

        private static void RequirePreservableBody(string? body, byte[]? rtfCompressed, bool bodyIsHtml)
        {
            if (rtfCompressed == null && bodyIsHtml && !string.IsNullOrWhiteSpace(body))
            {
                throw new InvalidOperationException(
                    "Источник отдал описание в HTML без RTF. Запись не начата: на Exchange 2007 нельзя подтвердить перенос оформления через текст.");
            }
        }

        private static void ApplyBody(Appointment appointment, string? body, byte[]? rtfCompressed, bool bodyIsHtml)
        {
            // Календарь: текст Body (OWA/EAS) и RTF. Для явно текстового тела не трогаем угловые скобки.
            string plain = bodyIsHtml ? EventBody.ToPlainText(body) : body ?? string.Empty;
            if (plain.Length > 0)
            {
                appointment.Body = new MessageBody(BodyType.Text, plain);
            }
            else if (body != null && rtfCompressed is null)
            {
                appointment.Body = new MessageBody(BodyType.Text, string.Empty);
            }

            if (rtfCompressed != null)
            {
                appointment.SetExtendedProperty(MapiProperties.RtfCompressed, rtfCompressed);
                appointment.SetExtendedProperty(MapiProperties.RtfInSync, true);
            }
        }

        /// <summary>Поля копии из события источника (одно место для создания и перезаписи — DRY).</summary>
        private void Fill(Appointment appointment, SourceItem item, string contentHash, RecurrenceClip.Write? clip)
        {
            DateTime startUtc = item.StartUtc;
            DateTime endUtc = item.EndUtc;
            if (clip != null && clip.Clipped)
            {
                (startUtc, endUtc) = RecurrenceClip.ShiftTimes(item, clip.StartDate, _writeZone);
            }

            (DateTime start, DateTime end) = EwsFieldMapper.TimesForWrite(startUtc, endUtc, item.IsAllDay, _calendarZone);
            appointment.Subject = item.Subject;
            appointment.Location = item.Location;
            // Пояс события — пояс календаря приёмника. У новой копии он и так берётся из канала записи, а у
            // перезаписываемой (Bind) не загружен, и Exchange 2007 без него не меняет время (проверено вживую).
            appointment.StartTimeZone = _calendarZone;
            appointment.Start = start;
            appointment.End = end;
            appointment.IsAllDayEvent = item.IsAllDay;
            appointment.LegacyFreeBusyStatus = EwsFieldMapper.ToEws(item.Busy);
            appointment.Sensitivity = EwsFieldMapper.ToEws(item.Sensitivity);
            appointment.IsReminderSet = false;

            // Категории — названиями; цвет копии задаёт список категорий приёмника. Пустые у перезаписываемой копии —
            // удаление поля (DeleteItemField): категории, снятые в источнике, снимаются и в копии.
            if (item.Categories.Count > 0)
            {
                appointment.Categories = new StringList(item.Categories);
            }
            else if (!appointment.IsNew)
            {
                appointment.Categories = null;
            }

            appointment.SetExtendedProperty(BridgeExtendedProperties.SourceId, item.SourceId);
            appointment.SetExtendedProperty(BridgeExtendedProperties.ContentHash, contentHash);
            RecurrenceRule? recurrence = clip?.Rule ?? item.Recurrence;
            if (recurrence != null)
            {
                appointment.Recurrence = EwsRecurrenceMapper.ToEws(recurrence);
            }

            if (clip != null && clip.Clipped)
            {
                appointment.SetExtendedProperty(BridgeExtendedProperties.SeriesClipped, "1");
                appointment.SetExtendedProperty(
                    BridgeExtendedProperties.SeriesStart,
                    clip.Original.StartDate.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture));
            }
        }

        /// <summary>
        /// Исключения серии: повторение копии находится по исходному началу (у события «на весь день» — по местной дате
        /// календаря приёмника), затем удаляется или переписывается.
        ///  - Удалённого повторения в копии нет — цель достигнута.
        ///  - Изменённого повторения в копии нет: серия не считается перенесённой целиком, прежнюю копию не заменяем.
        ///  - Ошибка удаления повторения (DeleteItems сообщает её в ответе) — отказ.
        /// </summary>
        private async Task<IReadOnlyList<string>> ApplyExceptionsAsync(
            ItemId masterId,
            SourceItem item,
            RecurrenceClip.Write? clip,
            IReadOnlyDictionary<long, IReadOnlyList<AttachmentContent>> occurrenceAttachments,
            CancellationToken cancellationToken)
        {
            var remarks = new List<string>();
            string? uid = await ReadSeriesUidAsync(masterId, cancellationToken).ConfigureAwait(false);

            // Без UID повторение своей серии не отличить от чужого события в то же время — а дальше удаление. Не рисковать.
            if (string.IsNullOrEmpty(uid))
            {
                throw new InvalidOperationException("Сервер не вернул идентификатор созданной серии — исключения серии не применены.");
            }

            string seriesUid = uid!;
            foreach (SourceException exception in item.Exceptions)
            {
                if (clip != null && !RecurrenceClip.IncludesException(clip, exception, _writeZone))
                {
                    continue;
                }

                DateTime expected = ExpectedOccurrenceStart(exception.OriginalStartUtc, item.IsAllDay);
                ItemId? occurrenceId = await _read.RunAsync(
                    service => FindOccurrenceId(service, seriesUid, expected, item.IsAllDay),
                    cancellationToken).ConfigureAwait(false);

                if (occurrenceId is null)
                {
                    if (!exception.IsDeleted)
                    {
                        throw new InvalidOperationException(
                            "Не найдено изменённое повторение от "
                            + TimeZoneInfo.ConvertTimeFromUtc(expected, _calendarZone).ToString("dd.MM.yyyy HH:mm", System.Globalization.CultureInfo.InvariantCulture)
                            + ". Копия серии не подтверждена; прежняя копия не заменена.");
                    }

                    continue;
                }

                if (exception.IsDeleted)
                {
                    await _write.RunAsync(
                        service => RequireDeleted(service.DeleteItems(
                            new[] { occurrenceId }, DeleteMode.HardDelete, SendCancellationsMode.SendToNone, AffectedTaskOccurrence.AllOccurrences)),
                        cancellationToken).ConfigureAwait(false);
                    continue;
                }

                string? subject = SourceException.IfDifferent(exception.Subject, item.Subject);
                string? location = SourceException.IfDifferent(exception.Location, item.Location);
                string? body = exception.DescriptionForWrite(item);
                await _write.RunAsync(
                    service =>
                    {
                        Appointment occurrence = Appointment.Bind(service, occurrenceId, new PropertySet(BasePropertySet.IdOnly));
                        (DateTime start, DateTime end) = EwsFieldMapper.TimesForWrite(exception.StartUtc!.Value, exception.EndUtc!.Value, item.IsAllDay, _calendarZone);
                        // Exchange 2007: при смене времени нужен пояс события (EWS Managed API проверяет до отправки).
                        occurrence.StartTimeZone = _calendarZone;
                        occurrence.Start = start;
                        occurrence.End = end;
                        if (subject != null)
                        {
                            occurrence.Subject = subject;
                        }

                        if (location != null)
                        {
                            occurrence.Location = location;
                        }

                        if (exception.IsPrivate)
                        {
                            occurrence.Sensitivity = Sensitivity.Private;
                        }

                        // Свои категории повторения; без своих оно наследует категории серии (копия серии только что создана).
                        if (exception.Categories?.Count > 0)
                        {
                            occurrence.Categories = new StringList(exception.Categories);
                        }

                        occurrence.Update(ConflictResolutionMode.AlwaysOverwrite, SendInvitationsOrCancellationsMode.SendToNone);
                    },
                    cancellationToken).ConfigureAwait(false);

                if (occurrenceAttachments.TryGetValue(exception.OriginalStartUtc.Ticks, out IReadOnlyList<AttachmentContent> files)
                    && files.Count > 0)
                {
                    await AddAttachmentsAsync(occurrenceId, files, cancellationToken).ConfigureAwait(false);
                }

                if (body != null || exception.RtfCompressed != null)
                {
                    await WriteBodyAsync(occurrenceId, body, exception.RtfCompressed, exception.BodyIsHtml, cancellationToken).ConfigureAwait(false);
                }

                // Снять у одного повторения категории серии Exchange 2007 не даёт: удаление поля у повторения он отклоняет
                // (ErrorInvalidPropertyDelete, и для item:Categories, и для расширенного свойства), а пустой список
                // пропускает без изменений (проверено вживую). Повторение остаётся с категориями серии — человек видит это в итоге.
                if (exception.Categories?.Count == 0 && item.Categories.Count > 0)
                {
                    remarks.Add(
                        "у повторения от "
                        + TimeZoneInfo.ConvertTimeFromUtc(expected, _calendarZone).ToString("dd.MM.yyyy HH:mm", System.Globalization.CultureInfo.InvariantCulture)
                        + " остались категории серии: снять их у одного повторения сервер не позволяет");
                }
            }

            return remarks;
        }

        private Task<string?> ReadSeriesUidAsync(ItemId masterId, CancellationToken cancellationToken)
        {
            return _read.RunAsync(
                service =>
                {
                    Appointment master = Appointment.Bind(service, masterId, new PropertySet(BasePropertySet.IdOnly, AppointmentSchema.ICalUid));
                    return master.TryGetProperty(AppointmentSchema.ICalUid, out string value) ? value : null;
                },
                cancellationToken);
        }

        /// <summary>
        /// Повторение своей серии в CalendarView. Без потолка и без проверки MoreAvailable Exchange 2007 обрезает
        /// плотный день, IndexOf не находит вхождение, полный отпечаток всё равно ставится — правка больше не едет.
        /// Обрезанный ответ дробим, из усечённого списка не выбираем.
        /// </summary>
        private ItemId? FindOccurrenceId(ExchangeService service, string seriesUid, DateTime expected, bool isAllDay)
        {
            return FindOccurrenceId(
                service,
                seriesUid,
                expected,
                isAllDay,
                expected - OccurrencePick.SearchWindow,
                expected + OccurrencePick.SearchWindow);
        }

        private ItemId? FindOccurrenceId(
            ExchangeService service,
            string seriesUid,
            DateTime expected,
            bool isAllDay,
            DateTime windowStart,
            DateTime windowEnd)
        {
            var view = new CalendarView(windowStart, windowEnd, OccurrenceViewLimit)
            {
                PropertySet = new PropertySet(
                    BasePropertySet.IdOnly,
                    AppointmentSchema.Start,
                    AppointmentSchema.ICalUid,
                    AppointmentSchema.AppointmentType),
            };

            FindItemsResults<Appointment>? found;
            try
            {
                found = service.FindAppointments(_calendar, view);
            }
            catch (ServiceResponseException ex) when (ex.ErrorCode == ServiceError.ErrorExceededFindCountLimit)
            {
                found = null;
            }

            if (found != null && !found.MoreAvailable)
            {
                var candidates = new OccurrencePick.Candidate[found.Items.Count];
                for (int i = 0; i < found.Items.Count; i++)
                {
                    Appointment a = found.Items[i];
                    a.TryGetProperty(AppointmentSchema.ICalUid, out string u);
                    a.TryGetProperty(AppointmentSchema.Start, out DateTime start);
                    bool series = a.TryGetProperty(AppointmentSchema.AppointmentType, out AppointmentType type)
                        && (type == AppointmentType.Occurrence || type == AppointmentType.Exception);
                    candidates[i] = new OccurrencePick.Candidate(u, TimeMapper.ToUtc(start), series);
                }

                int? index = OccurrencePick.IndexOf(candidates, seriesUid, expected, isAllDay, _writeZone);
                return index is int at ? found.Items[at].Id : null;
            }

            TimeSpan span = windowEnd - windowStart;
            if (span <= TimeSpan.FromMinutes(15))
            {
                throw new InvalidOperationException(
                    "В календаре приёмника слишком много событий в эти сутки, повторение серии не удалось прочитать целиком.");
            }

            DateTime mid = windowStart + TimeSpan.FromTicks(span.Ticks / 2);
            return FindOccurrenceId(service, seriesUid, expected, isAllDay, windowStart, mid)
                ?? FindOccurrenceId(service, seriesUid, expected, isAllDay, mid, windowEnd);
        }

        /// <summary>
        /// Где копия серии ставит повторение с этим исходным началом: обычное событие — в тот же момент, «на весь день» —
        /// в полночь той же местной даты календаря приёмника (<see cref="EwsFieldMapper.TimesForWrite"/>, DRY).
        /// </summary>
        private DateTime ExpectedOccurrenceStart(DateTime originalStartUtc, bool isAllDay)
        {
            if (!isAllDay)
            {
                return originalStartUtc;
            }

            DateTime local = EwsFieldMapper.TimesForWrite(originalStartUtc, originalStartUtc, true, _calendarZone).Start;
            return TimeZoneInfo.ConvertTimeToUtc(local, _calendarZone);
        }
    }
}
