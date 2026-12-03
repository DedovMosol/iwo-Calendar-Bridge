using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using IwoBridge.Core.Errors;
using IwoBridge.Core.Sync;
using IwoBridge.Core.Time;

namespace IwoBridge.Outlook
{
    /// <summary>
    /// Календарь Outlook как источник копирования — только чтение, ничего в Outlook не меняется.
    ///
    /// Чтение в два шага:
    ///  1. Таблица папки (<c>Folder.GetTable</c>) — быстрый перечень всех событий без открытия каждого: идентификатор,
    ///     начало, конец, признак серии и конец серии, метка копии моста. По ней отбираются события, пересекающие период
    ///     (с запасом в сутки), и запрошенные по идентификатору. Копии, сделанные этой программой (если источник сам
    ///     чей-то приёмник), не читаются: иначе при встречной настройке копировались бы копии копий.
    ///  2. Отобранные события открываются целиком: поля, правило серии, исключения, имена вложений, описание в RTF;
    ///     точная проверка попадания в период — по полям самого события.
    /// Идентификатор события — GlobalAppointmentID (не меняется при переносе в другую папку и совпадает с UID, который
    /// видит Exchange); если его нет — EntryID. Встреча копируется простым событием: участники не переносятся.
    /// Каждый объект COM освобождается сразу после использования, и на пути ошибки тоже (<see cref="Com.Release"/>).
    /// </summary>
    internal sealed class OutlookSource : ISourceCalendar
    {
        // Свойства MAPI по пространству имён: в таблице их даты приходят в UTC (а по обычным именам — в местном времени).
        private const string GlobalIdProp = "http://schemas.microsoft.com/mapi/id/{6ED8DA90-450B-101B-98DA-00AA003F1305}/00030102";
        private static readonly string[] TableProperties =
        {
            "EntryID", OutlookProperties.Start, OutlookProperties.End,
            OutlookProperties.Recurring, OutlookProperties.ClipEnd, GlobalIdProp, OutlookProperties.UnicodeColumn(OutlookProperties.SourceId),
        };

        // PR_ATTACH_LONG_FILENAME и PR_ATTACH_FILENAME: сначала Unicode, затем ANSI для старых хранилищ.
        private static readonly string[] AttachNameProps =
        {
            OutlookProperties.AttachmentLongName,
            "http://schemas.microsoft.com/mapi/proptag/0x3707001E",
            "http://schemas.microsoft.com/mapi/proptag/0x3704001F",
            "http://schemas.microsoft.com/mapi/proptag/0x3704001E",
        };

        private const int AttachmentPropertyFailure = unchecked((int)0x80004005); // E_FAIL
        private const int AttachmentPropertyMissing = OutlookProperties.Missing;

        // OlAttachmentType: файл, вложенное письмо или элемент (сохраняется как .msg), ссылка, объект OLE.
        private const int OlByValue = 1;
        private const int OlEmbeddedItem = 5;
        private const int OlOLE = 6;

        // Запас при отборе по таблице: точное сравнение — по полям события.
        private static readonly TimeSpan Slack = TimeSpan.FromDays(1);
        private static readonly CultureInfo Russian = CultureInfo.GetCultureInfo("ru-RU");

        private const int OlPrivate = 2;
        private const int OlConfidential = 3;

        private readonly OutlookSession _session;
        private readonly OutlookCalendarRef _calendar;
        private readonly object _sync = new object();
        private Dictionary<string, string> _entryBySource = new Dictionary<string, string>(StringComparer.Ordinal);

        // Хранилище папки, открытой последним чтением: общий календарь, открытый заново по имени владельца, может лежать в
        // хранилище с другим идентификатором, чем запомненный.
        private string _storeId;

        // Номер последнего начатого чтения: итог более старого (например, вернувшегося после зависания) не затирает новый.
        private int _generation;

        public OutlookSource(OutlookSession session, OutlookCalendarRef calendar)
        {
            _session = session;
            _calendar = calendar;
            _storeId = calendar.StoreId;
        }

        public string Label => "Outlook: " + _calendar.Label;

        internal OutlookCalendarRef Calendar => _calendar;

        internal OutlookSession Session => _session;

        /// <summary>Переносятся файлы и вложенные элементы; ссылки (файл не в событии) и объекты OLE — нет.</summary>
        internal static bool IsCopied(int attachmentType) =>
            attachmentType == OlByValue || attachmentType == OlEmbeddedItem || attachmentType == OlOLE;

        /// <summary>
        /// Имя вложения в копии. Вложенное письмо или событие Outlook сохраняет в формате .msg — у копии оно с этим
        /// расширением и открывается в Outlook двойным щелчком.
        /// </summary>
        internal static string AttachmentName(string? fileName, int attachmentType)
        {
            string name = string.IsNullOrWhiteSpace(fileName) ? "вложение" : fileName!.Trim();
            if (attachmentType == OlEmbeddedItem && !name.EndsWith(".msg", StringComparison.OrdinalIgnoreCase))
            {
                return name + ".msg";
            }

            if (attachmentType == OlOLE && name.IndexOf('.') < 0)
            {
                return name + ".bin";
            }

            return name;
        }

        /// <summary>FileName у старых вложений может быть недоступен. Не пропускаем файл: берём сохранённое имя из MAPI или DisplayName.</summary>
        internal static string ReadAttachmentName(object value, int type)
        {
            dynamic attachment = value;
            string? name = AttachmentText(() => attachment.FileName);
            if (name is null)
            {
                dynamic? accessor = null;
                try
                {
                    accessor = AttachmentProperty(() => attachment.PropertyAccessor);
                    if (accessor != null)
                    {
                        foreach (string property in AttachNameProps)
                        {
                            name = AttachmentText(() => accessor.GetProperty(property));
                            if (name != null)
                            {
                                break;
                            }
                        }
                    }
                }
                finally
                {
                    Com.Release(accessor);
                }

                name ??= AttachmentText(() => attachment.DisplayName);
            }

            if (name is null)
            {
                throw new InvalidOperationException("Outlook не вернул имя вложения ни через FileName, ни через MAPI или DisplayName.");
            }

            return AttachmentName(name, type);
        }

        private static string? AttachmentText(Func<object?> read) =>
            AttachmentProperty(read) is string value && !string.IsNullOrWhiteSpace(value) ? value : null;

        private static object? AttachmentProperty(Func<object?> read)
        {
            try
            {
                return read();
            }
            catch (COMException ex) when (ex.ErrorCode == AttachmentPropertyFailure || ex.ErrorCode == AttachmentPropertyMissing)
            {
                return null;
            }
        }

        /// <summary>Есть ли в RTF вставленная картинка (тогда описание переносится, даже если текста нет).</summary>
        internal static bool ContainsPicture(byte[] rtf) => MapiRtf.HasPicture(rtf);

        /// <summary>cid вложения без угловых скобок; пусто — обычный файл.</summary>
        internal static string? NormalizeContentId(object? value)
        {
            if (!(value is string text) || text.Trim().Length == 0)
            {
                return null;
            }

            string id = text.Trim();
            if (id.Length >= 2 && id[0] == '<' && id[id.Length - 1] == '>')
            {
                id = id.Substring(1, id.Length - 2).Trim();
            }

            return id.Length == 0 ? null : id;
        }

        public Task<SourceRead> ReadAsync(
            DateTime windowStartUtc,
            DateTime windowEndUtc,
            IReadOnlyCollection<string> referencedSourceIds,
            IProgress<int>? progress,
            CancellationToken cancellationToken)
        {
            var referenced = new HashSet<string>(referencedSourceIds ?? Array.Empty<string>(), StringComparer.OrdinalIgnoreCase);
            DateTime from = TimeMapper.ToUtc(windowStartUtc) - Slack;
            DateTime to = TimeMapper.ToUtc(windowEndUtc) + Slack;
            int generation = Interlocked.Increment(ref _generation);
            return _session.RunAsync(
                ns =>
                {
                    List<Row> rows;
                    string storeId;
                    Dictionary<string, CategoryColor> colors;
                    dynamic folder = OutlookSession.OpenFolder((object)ns, _calendar);
                    try
                    {
                        storeId = (string)folder.StoreID;
                        rows = ReadTable((object)folder, cancellationToken);
                        colors = ReadCategoryColors((object)ns, (object)folder);
                    }
                    finally
                    {
                        Com.Release(folder);
                    }

                    // У события без глобального идентификатора копия помечена его EntryID — запрошенное ищется и по нему.
                    Row[] chosen = rows.Where(r => referenced.Contains(r.GlobalId) || referenced.Contains(r.EntryId) || TimeWindow.Overlaps(r.Start, r.SpanEnd, from, to)).ToArray();
                    var items = new List<SourceItem>(chosen.Length);
                    var entries = new Dictionary<string, string>(StringComparer.Ordinal);
                    int unreadable = 0;
                    string? firstFailure = null;
                    var warnings = new List<string>();
                    foreach (Row row in chosen)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        StaWorker.Touch();
                        SourceItem? item = ReadItem((object)ns, row, storeId, warnings, out string? failure);
                        if (item is null)
                        {
                            if (failure != null)
                            {
                                unreadable++;
                                firstFailure = firstFailure ?? failure;
                            }

                            continue;
                        }

                        // Точное попадание — по полям события; запрошенные по идентификатору — всегда.
                        if (referenced.Contains(item.SourceId) || TimeWindow.Overlaps(item.StartUtc, item.SpanEndUtc, windowStartUtc, windowEndUtc))
                        {
                            items.Add(item);
                            entries[item.SourceId] = row.EntryId;
                        }

                        progress?.Report(items.Count);
                    }

                    lock (_sync)
                    {
                        if (generation == _generation)
                        {
                            _entryBySource = entries;
                            _storeId = storeId;
                        }
                    }

                    return new SourceRead(
                        items,
                        unreadable == 0 ? null : "Не прочитано событий Outlook: " + unreadable + ". Первое — " + firstFailure,
                        warnings,
                        colors);
                },
                cancellationToken);
        }

        public Task<IReadOnlyList<AttachmentContent>> LoadAttachmentsAsync(SourceItem item, CancellationToken cancellationToken)
        {
            if (item is null)
            {
                throw new ArgumentNullException(nameof(item));
            }

            string? entryId;
            string storeId;
            lock (_sync)
            {
                _entryBySource.TryGetValue(item.SourceId, out entryId);
                storeId = _storeId;
            }

            if (entryId is null)
            {
                throw new InvalidOperationException("Событие Outlook не найдено среди прочитанных — постройте предпросмотр заново.");
            }

            return _session.RunAsync<IReadOnlyList<AttachmentContent>>(
                ns =>
                {
                    var list = new List<AttachmentContent>();
                    string temp = Path.Combine(Path.GetTempPath(), "iwo-attach-" + Guid.NewGuid().ToString("N"));
                    dynamic? appointment = null, attachments = null;
                    try
                    {
                        appointment = OperationStep.Run<object>("Outlook GetItemFromID: открытие события для чтения вложений",
                            () => ns.GetItemFromID(entryId, storeId));
                        attachments = OperationStep.Run<object>("Outlook: открытие списка вложений", () => appointment.Attachments);
                        OperationStep.Run("Outlook: создание временной папки для вложений", () => { Directory.CreateDirectory(temp); });
                        int count = (int)attachments.Count;
                        for (int i = 1; i <= count; i++)
                        {
                            dynamic attachment = attachments.Item(i);
                            try
                            {
                                int type = (int)attachment.Type;
                                if (IsCopied(type))
                                {
                                    // Outlook отдаёт содержимое только файлом: временный файл удаляется сразу после чтения.
                                    string path = Path.Combine(temp, i.ToString(CultureInfo.InvariantCulture));
                                    OperationStep.Run("Outlook SaveAsFile: сохранение вложения № " + i + " (тип " + type + ")",
                                        () => { attachment.SaveAsFile(path); });
                                    list.Add(LoadAttachment((object)attachment, type, path));
                                    File.Delete(path);
                                }
                            }
                            finally
                            {
                                Com.Release(attachment);
                            }

                            StaWorker.Touch();
                        }
                    }
                    finally
                    {
                        Com.Release(attachments);
                        Com.Release(appointment);
                        DeleteQuietly(temp);
                    }

                    return list;
                },
                cancellationToken);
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

            string? entryId;
            string storeId;
            lock (_sync)
            {
                _entryBySource.TryGetValue(item.SourceId, out entryId);
                storeId = _storeId;
            }

            if (entryId is null)
            {
                throw new InvalidOperationException("Событие Outlook не найдено среди прочитанных — постройте предпросмотр заново.");
            }

            DateTime want = TimeZoneInfo.ConvertTimeFromUtc(occurrence.OriginalStartUtc, TimeZoneInfo.Local).Date;
            return _session.RunAsync<IReadOnlyList<AttachmentContent>>(
                ns =>
                {
                    var list = new List<AttachmentContent>();
                    string temp = Path.Combine(Path.GetTempPath(), "iwo-attach-" + Guid.NewGuid().ToString("N"));
                    dynamic? appointment = null, pattern = null, found = null, occItem = null, attachments = null;
                    try
                    {
                        appointment = OperationStep.Run<object>("Outlook GetItemFromID: открытие серии для чтения вложений повторения",
                            () => ns.GetItemFromID(entryId, storeId));
                        pattern = OperationStep.Run<object>("Outlook GetRecurrencePattern: открытие правила серии", () => appointment.GetRecurrencePattern());
                        found = OperationStep.Run<object>("Outlook: открытие исключений серии", () => pattern.Exceptions);
                        int count = (int)found.Count;
                        for (int i = 1; i <= count; i++)
                        {
                            dynamic ex = found.Item(i);
                            try
                            {
                                if ((bool)ex.Deleted)
                                {
                                    continue;
                                }

                                DateTime original = ((DateTime)ex.OriginalDate).Date;
                                if (original != want)
                                {
                                    continue;
                                }

                                occItem = ex.AppointmentItem;
                                break;
                            }
                            finally
                            {
                                Com.Release(ex);
                            }
                        }

                        if (occItem is null)
                        {
                            return Array.Empty<AttachmentContent>();
                        }

                        attachments = OperationStep.Run<object>("Outlook: открытие списка вложений повторения", () => occItem.Attachments);
                        OperationStep.Run("Outlook: создание временной папки для вложений", () => { Directory.CreateDirectory(temp); });
                        int n = (int)attachments.Count;
                        for (int i = 1; i <= n; i++)
                        {
                            dynamic attachment = attachments.Item(i);
                            try
                            {
                                int type = (int)attachment.Type;
                                if (IsCopied(type))
                                {
                                    string path = Path.Combine(temp, i.ToString(CultureInfo.InvariantCulture));
                                    OperationStep.Run("Outlook SaveAsFile: сохранение вложения № " + i + " (тип " + type + ")",
                                        () => { attachment.SaveAsFile(path); });
                                    list.Add(LoadAttachment((object)attachment, type, path));
                                    File.Delete(path);
                                }
                            }
                            finally
                            {
                                Com.Release(attachment);
                            }

                            StaWorker.Touch();
                        }
                    }
                    finally
                    {
                        Com.Release(attachments);
                        Com.Release(occItem);
                        Com.Release(found);
                        Com.Release(pattern);
                        Com.Release(appointment);
                        DeleteQuietly(temp);
                    }

                    return list;
                },
                cancellationToken);
        }

        private static AttachmentContent LoadAttachment(object attachment, int type, string path)
        {
            string name = OperationStep.Run("Outlook: имя файла вложения", () => ReadAttachmentName(attachment, type));
            string? cid = TryContentId(attachment);
            bool inline = cid != null && AttachmentProperty(() => OutlookProperties.ReadOptional(attachment, OutlookProperties.AttachmentFlags)) is int flags
                && (flags & OutlookProperties.MhtmlReference) != 0;
            return new AttachmentContent(name, File.ReadAllBytes(path), cid, RenderingPosition(attachment),
                isEmbeddedObject: type == OlOLE, isInlinePicture: inline);
        }

        internal static void DeleteQuietly(string directory)
        {
            try
            {
                if (Directory.Exists(directory))
                {
                    Directory.Delete(directory, recursive: true);
                }
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                // Антивирус держит файл — временная папка уберётся очисткой системы; исходная ошибка не подменяется.
            }
        }

        private static List<Row> ReadTable(object folder, CancellationToken cancellationToken)
        {
            var rows = new List<Row>();
            OutlookCalendarTable.Visit(folder, TableProperties, requiredCount: 6, cancellationToken, (row, values, available) =>
            {
                if (values[6] is string mark && mark.Length > 0)
                {
                    return;
                }

                if (!(values[0] is string entryId) || entryId.Length == 0)
                {
                    throw new InvalidOperationException("Outlook не вернул идентификатор события источника; снимок неполон.");
                }

                string globalId = values[5] is Array ? (string)((dynamic)row).BinaryToString(6) : string.Empty;
                // Таблица — только предварительный фильтр. Открываем элемент, если по строке нельзя установить его даты.
                if (!(values[1] is DateTime start) || !(values[2] is DateTime end) || end < start)
                {
                    rows.Add(new Row(entryId, globalId, DateTime.MinValue, DateTime.MaxValue, checkMark: !available[6]));
                    return;
                }

                bool recurring = values[3] is bool b && b;
                DateTime spanEnd = recurring ? values[4] is DateTime clip ? TimeMapper.ToUtc(clip) : DateTime.MaxValue : TimeMapper.ToUtc(end);
                rows.Add(new Row(entryId, globalId, TimeMapper.ToUtc(start), spanEnd, checkMark: !available[6]));
            });
            return rows;
        }

        private static SourceItem? ReadItem(dynamic ns, Row row, string storeId, List<string> warnings, out string? failure)
        {
            failure = null;
            string step = "событие";
            dynamic? appointment = null;
            try
            {
                appointment = ns.GetItemFromID(row.EntryId, storeId);
                if (row.CheckMark && OutlookProperties.ReadOptional((object)appointment, OutlookProperties.SourceId) is string mark && mark.Length > 0)
                {
                    return null; // Это копия, а не непрочитанное событие.
                }

                string subject = (string)appointment.Subject;
                string globalId = (string)appointment.GlobalAppointmentID;
                string sourceId = string.IsNullOrEmpty(globalId) ? row.EntryId : globalId;
                DateTime start = TimeMapper.ToUtc((DateTime)appointment.StartUTC);
                DateTime end = TimeMapper.ToUtc((DateTime)appointment.EndUTC);
                bool allDay = (bool)appointment.AllDayEvent;
                var busy = (FreeBusy)(int)appointment.BusyStatus;
                var sensitivity = (ItemSensitivity)(int)appointment.Sensitivity;

                step = "вложения";
                List<SyncAttachment> attachments = ReadAttachments((object)appointment, subject, warnings);

                // Описание с оформлением и картинками — RTF, как его хранит Outlook. Пустое описание (у Outlook это
                // всё равно RTF-заготовка в десятки КБ) не переносится: копия получит пустой текст.
                step = "описание";
                (string body, byte[]? rtf, bool bodyIsHtml) = ReadDescription((object)appointment);

                step = "категории";
                IReadOnlyList<string> categories = ReadCategories((object)appointment);

                RecurrenceRule? rule = null;
                DateTime? seriesEnd = null;
                string? zoneId = null;
                var exceptions = new List<SourceException>();
                if ((bool)appointment.IsRecurring)
                {
                    step = "правило серии";
                    (rule, seriesEnd, zoneId) = ReadSeries((object)appointment, subject, end, categories, rtf, exceptions, warnings);
                }

                return new SourceItem(
                    sourceId, subject, (string)appointment.Location, body, start, end, allDay, busy, sensitivity, rule, seriesEnd, exceptions, attachments, rtf,
                    categories, zoneId, bodyIsHtml);
            }
#pragma warning disable CA1031 // Непрочитанное событие делает чтение неполным (без удалений), но не обрывает его.
            catch (Exception ex) when (!OutlookSession.IsFatal(ex))
#pragma warning restore CA1031
            {
                // Сбой всего Outlook (закрыт, упал, занят) сюда не попадает: чтение прерывается целиком и повторяется после
                // переподключения, а не помечает все оставшиеся события непрочитанными.
                string? detail = OperationStep.Of(ex);
                failure = step + ": " + (detail is null ? string.Empty : detail + ": ")
                    + ex.GetType().Name + " (0x" + ex.HResult.ToString("X8", CultureInfo.InvariantCulture) + "): " + ex.Message;
                return null;
            }
            finally
            {
                Com.Release(appointment);
            }
        }

        private static List<SyncAttachment> ReadAttachments(dynamic appointment, string subject, List<string> warnings)
        {
            var attachments = new List<SyncAttachment>();
            dynamic list = OperationStep.Run<object>("Outlook: открытие списка вложений", () => appointment.Attachments);
            try
            {
                int count = OperationStep.Run("Outlook: число вложений", () => (int)list.Count);
                for (int i = 1; i <= count; i++)
                {
                    dynamic attachment = OperationStep.Run<object>("Outlook: открытие вложения", () => list.Item(i));
                    try
                    {
                        int type = OperationStep.Run("Outlook: тип вложения", () => (int)attachment.Type);
                        if (IsCopied(type))
                        {
                            string fileName = OperationStep.Run("Outlook: имя файла вложения", () => ReadAttachmentName((object)attachment, type));
                            int length = OperationStep.Run("Outlook: размер вложения", () => (int)attachment.Size);
                            attachments.Add(new SyncAttachment(fileName, length));
                        }
                        else
                        {
                            string displayName = OperationStep.Run("Outlook: имя ссылки на вложение", () => (string)attachment.DisplayName);
                            warnings.Add("«" + subject + "»: вложение «" + displayName + "» — ссылка на файл вне события, в копию не переносится.");
                        }
                    }
                    finally
                    {
                        Com.Release(attachment);
                    }
                }
            }
            finally
            {
                Com.Release(list);
            }

            return attachments;
        }

        private static (RecurrenceRule Rule, DateTime? SeriesEnd, string? ZoneId) ReadSeries(
            dynamic appointment, string subject, DateTime end, IReadOnlyList<string> categories, byte[]? seriesRtf,
            List<SourceException> exceptions, List<string> warnings)
        {
            dynamic timeZone = appointment.StartTimeZone;
            string zoneId;
            try
            {
                zoneId = (string)timeZone.ID;
            }
            finally
            {
                Com.Release(timeZone);
            }

            TargetTimeZone zone = TargetTimeZone.FromRules(TimeZoneInfo.FindSystemTimeZoneById(zoneId));
            dynamic pattern = appointment.GetRecurrencePattern();
            dynamic? found = null;
            try
            {
                var p = new OutlookPattern
                {
                    RecurrenceType = (int)pattern.RecurrenceType,
                    Interval = (int)pattern.Interval,
                    DayOfWeekMask = (int)pattern.DayOfWeekMask,
                    DayOfMonth = (int)pattern.DayOfMonth,
                    MonthOfYear = (int)pattern.MonthOfYear,
                    Instance = (int)pattern.Instance,
                    PatternStartDate = (DateTime)pattern.PatternStartDate,
                    PatternEndDate = (DateTime)pattern.PatternEndDate,
                    NoEndDate = (bool)pattern.NoEndDate,
                };
                RecurrenceRule rule = OutlookRecurrenceMapper.ToRule(p);
                DateTime? seriesEnd = null;
                if (!p.NoEndDate)
                {
                    // Конец последнего повторения: его начало (дата окончания правила + время начала) плюс длительность —
                    // а не время конца в тот же день: у события через полночь и «на весь день» конец — на следующие сутки.
                    DateTime lastStartLocal = p.PatternEndDate.Date + ((DateTime)pattern.StartTime).TimeOfDay;
                    seriesEnd = zone.LocalToUtc(lastStartLocal.AddMinutes((int)pattern.Duration));
                    if (seriesEnd < end)
                    {
                        seriesEnd = end;
                    }
                }

                found = pattern.Exceptions;
                int count = (int)found.Count;
                for (int i = 1; i <= count; i++)
                {
                    dynamic exception = found.Item(i);
                    try
                    {
                        exceptions.Add(ReadException((object)exception, subject, categories, warnings, seriesRtf, (bool)appointment.AllDayEvent));
                    }
                    finally
                    {
                        Com.Release(exception);
                    }
                }

                return (rule, seriesEnd, string.Equals(zoneId, TimeZoneInfo.Local.Id, StringComparison.OrdinalIgnoreCase) ? null : zoneId);
            }
            finally
            {
                Com.Release(found);
                Com.Release(pattern);
            }
        }

        private static SourceException ReadException(
            dynamic exception, string subject, IReadOnlyList<string> seriesCategories, List<string> warnings, byte[]? seriesRtf, bool seriesAllDay)
        {
            DateTime originalLocal = (DateTime)exception.OriginalDate;
            DateTime original = LocalToUtc(originalLocal);
            dynamic changed;
            try
            {
                if ((bool)exception.Deleted)
                {
                    return new SourceException(original, true);
                }

                changed = exception.AppointmentItem;
            }
            catch (COMException ex) when (!OutlookSession.IsFatal(ex))
            {
                // Ошибка открытия не означает удаление. Снимок серии неполон; CopyRunner не перезапишет её по нему.
                throw new InvalidOperationException("Серия «" + subject + "»: изменённое повторение от "
                    + originalLocal.ToString("dd.MM.yyyy", Russian) + " не открывается в Outlook; серия не прочитана целиком.", ex);
            }

            try
            {
                int sensitivity = (int)changed.Sensitivity;
                (string occurrenceBody, byte[]? rtf, bool bodyIsHtml) = ReadDescription((object)changed);
                if (rtf != null && seriesRtf != null && rtf.SequenceEqual(seriesRtf))
                {
                    rtf = null;
                }

                bool occurrenceAllDay = (bool)changed.AllDayEvent;
                return new SourceException(
                    original,
                    false,
                    TimeMapper.ToUtc((DateTime)changed.StartUTC),
                    TimeMapper.ToUtc((DateTime)changed.EndUTC),
                    (string)changed.Subject,
                    (string)changed.Location,
                    occurrenceBody,
                    isPrivate: sensitivity == OlPrivate || sensitivity == OlConfidential,
                    categories: EventCategories.OfOccurrence(ReadCategories((object)changed), seriesCategories),
                    rtfCompressed: rtf,
                    attachments: ReadAttachments((object)changed, (string)changed.Subject, warnings), bodyIsHtml: bodyIsHtml,
                    isAllDayOverride: occurrenceAllDay == seriesAllDay ? (bool?)null : occurrenceAllDay);
            }
            finally
            {
                Com.Release(changed);
            }
        }

        /// <summary>
        /// Местное время Outlook → UTC. Время, которого в поясе компьютера не было (час перевода стрелок вперёд, например
        /// в старых сериях до 2011 года), сдвигается на час вперёд — так его показывает и Outlook, а не обрывает чтение серии.
        /// </summary>
        internal static DateTime LocalToUtc(DateTime local) => LocalToUtc(local, TimeZoneInfo.Local);

        internal static DateTime LocalToUtc(DateTime local, TimeZoneInfo zone)
        {
            DateTime value = DateTime.SpecifyKind(local, DateTimeKind.Unspecified);
            if (zone.IsInvalidTime(value))
            {
                value = value.AddHours(1);
            }

            return TimeZoneInfo.ConvertTimeToUtc(value, zone);
        }

        /// <summary>
        /// RTF описания: Outlook 2010+ — <c>RTFBody</c> (сырой документ); Outlook 2007 — <c>PR_RTF_COMPRESSED</c>.
        /// Сбой всего Outlook не глотается: копия без оформления дала бы перезапись туда-сюда.
        /// </summary>
        private const int OlFormatHtml = 2;

        /// <summary>
        /// HTML-описание (BodyFormat HTML, картинки cid:), иначе обычный Body. HTMLBody как Body закрыт Object Model Guard.
        /// </summary>

        /// <summary>
        /// Текст или HTML плюс RTF, если его стоит копировать. HTML не отменяет RTF: календарь Exchange 2007 хранит
        /// описание в RTF, один HTML через EWS часто не записывается.
        /// </summary>
        internal static (string Body, byte[]? Rtf, bool IsHtml) ReadDescription(dynamic appointment)
        {
            string plain = (string)appointment.Body ?? string.Empty;
            (string body, bool isHtml) = Description((object)appointment, plain);
            byte[]? raw = ReadRtf((object)appointment);
            byte[]? rtf = MapiRtf.ShouldCopy(raw, plain) ? MapiRtf.EnsureCompressed(raw!) : null;
            return (body, rtf, isHtml);
        }

        private static (string Body, bool IsHtml) Description(dynamic appointment, string body)
        {
            try
            {
                int format = (int)appointment.BodyFormat;
                if (format == OlFormatHtml || string.IsNullOrWhiteSpace(body))
                {
                    string html = (string)appointment.HTMLBody;
                    if (!string.IsNullOrWhiteSpace(html) && (format == OlFormatHtml || EventBody.LooksLikeHtml(html)))
                    {
                        return (html, true);
                    }
                }
            }
#pragma warning disable CA1031 // Нет HTML — остаётся текст Body.
            catch (Exception ex) when (!OutlookSession.IsFatal(ex))
#pragma warning restore CA1031
            {
            }

            return (body, false);
        }

        internal static byte[]? ReadRtf(object item)
        {
            dynamic appointment = item;
            try
            {
                if (appointment.RTFBody is byte[] rtf && rtf.Length > 0)
                {
                    return rtf;
                }
            }
#pragma warning disable CA1031 // Нет RTFBody (Outlook 2007) — читаем MAPI.
            catch (Exception ex) when (!OutlookSession.IsFatal(ex))
#pragma warning restore CA1031
            {
            }

            dynamic? accessor = null;
            try
            {
                accessor = appointment.PropertyAccessor;
                return accessor.GetProperty(OutlookProperties.RtfCompressed) as byte[];
            }
#pragma warning disable CA1031 // Нет 0x1009 — остаётся текст Body.
            catch (Exception ex) when (!OutlookSession.IsFatal(ex))
#pragma warning restore CA1031
            {
                return null;
            }
            finally
            {
                Com.Release(accessor);
            }
        }

        private static int? RenderingPosition(object attachment) =>
            AttachmentProperty(() => OutlookProperties.ReadOptional(attachment, OutlookProperties.RenderingPosition)) is int offset && offset >= 0
                ? offset : (int?)null;

        internal static string? TryContentId(dynamic attachment)
        {
            dynamic? accessor = null;
            try
            {
                accessor = attachment.PropertyAccessor;
                return NormalizeContentId(accessor.GetProperty(OutlookProperties.ContentId));
            }
#pragma warning disable CA1031 // Нет cid — обычный файл. Сбой Outlook не глотается.
            catch (Exception ex) when (!OutlookSession.IsFatal(ex))
#pragma warning restore CA1031
            {
                return null;
            }
            finally
            {
                Com.Release(accessor);
            }
        }

        /// <summary>
        /// Категории события или повторения. Строка Categories пуста — категорий нет (свойство Keywords тогда не
        /// читается). Иначе точный список — из Keywords; не прочиталось — строка, разделённая разделителем списка Windows.
        /// </summary>
        internal static IReadOnlyList<string> ReadCategories(dynamic item)
        {
            string text = (string)item.Categories ?? string.Empty;
            if (text.Trim().Length == 0)
            {
                return Array.Empty<string>();
            }

            dynamic? accessor = null;
            try
            {
                accessor = item.PropertyAccessor;
                object value = accessor.GetProperty(OutlookProperties.Keywords);
                if (value is Array names)
                {
                    IReadOnlyList<string> exact = EventCategories.Normalize(names.OfType<string>());
                    if (exact.Count > 0)
                    {
                        return exact;
                    }
                }
            }
#pragma warning disable CA1031 // Точный список не прочитался — названия берутся из строки; сбой всего Outlook не глотается.
            catch (Exception ex) when (!OutlookSession.IsFatal(ex))
#pragma warning restore CA1031
            {
            }
            finally
            {
                Com.Release(accessor);
            }

            Interlocked.Increment(ref _keywordsFallbacks);
            return SplitCategories(text, ListSeparator());
        }

        private static int _keywordsFallbacks;

        /// <summary>Сколько раз точный список категорий не прочитался и названия взяты из строки (живая проверка Outlook).</summary>
        internal static int KeywordsFallbacks => Volatile.Read(ref _keywordsFallbacks);

        /// <summary>Строка категорий Outlook → названия: разделитель — разделитель списка Windows (у русской Windows «;»).</summary>
        internal static IReadOnlyList<string> SplitCategories(string? text, string? separator)
        {
            string delimiter = string.IsNullOrEmpty(separator) ? ";" : separator!;
            return EventCategories.Normalize((text ?? string.Empty).Split(new[] { delimiter }, StringSplitOptions.RemoveEmptyEntries));
        }

        /// <summary>Разделитель списка Windows (Control Panel\International\sList) — им Outlook разделяет категории в строке.</summary>
        private static string ListSeparator()
        {
            using (Microsoft.Win32.RegistryKey? key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Control Panel\International"))
            {
                if (key?.GetValue("sList") is string value && value.Length > 0)
                {
                    return value;
                }
            }

            return CultureInfo.CurrentCulture.TextInfo.ListSeparator;
        }

        /// <summary>
        /// Цвета категорий по названию: сначала список ящика, где лежит календарь (Store.Categories, Outlook 2010 и новее, —
        /// по нему Outlook раскрашивает и общий календарь), затем свой список профиля (Namespace.Categories, Outlook 2007 и
        /// новее). Список не открылся (нет прав, старый Outlook) — цвета этих категорий неизвестны, чтение продолжается.
        /// </summary>
        private static Dictionary<string, CategoryColor> ReadCategoryColors(dynamic ns, dynamic folder)
        {
            var colors = new Dictionary<string, CategoryColor>(StringComparer.OrdinalIgnoreCase);
            dynamic? store = null;
            try
            {
                store = folder.Store;
                AddColors((object)store, colors);
            }
#pragma warning disable CA1031 // Цвета — только подсказка в предпросмотре; копирование от них не зависит.
            catch (Exception ex) when (!OutlookSession.IsFatal(ex))
#pragma warning restore CA1031
            {
            }
            finally
            {
                Com.Release(store);
            }

            try
            {
                AddColors((object)ns, colors);
            }
#pragma warning disable CA1031 // Как выше.
            catch (Exception ex) when (!OutlookSession.IsFatal(ex))
#pragma warning restore CA1031
            {
            }

            return colors;
        }

        /// <summary>Категории списка (коллекция Categories хранилища или профиля) — в словарь, если названия там ещё нет.</summary>
        private static void AddColors(dynamic owner, Dictionary<string, CategoryColor> colors)
        {
            dynamic? list = null;
            try
            {
                list = owner.Categories;
                int count = (int)list.Count;
                for (int i = 1; i <= count; i++)
                {
                    StaWorker.Touch();
                    dynamic category = list.Item(i);
                    try
                    {
                        string name = ((string)category.Name ?? string.Empty).Trim();
                        int color = (int)category.Color;
                        if (name.Length > 0 && !colors.ContainsKey(name) && Enum.IsDefined(typeof(CategoryColor), color))
                        {
                            colors.Add(name, (CategoryColor)color);
                        }
                    }
                    finally
                    {
                        Com.Release(category);
                    }
                }
            }
            finally
            {
                Com.Release(list);
            }
        }

        private sealed class Row
        {
            public Row(string entryId, string globalId, DateTime start, DateTime spanEnd, bool checkMark)
            {
                EntryId = entryId;
                GlobalId = globalId;
                Start = start;
                SpanEnd = spanEnd < start ? start : spanEnd;
                CheckMark = checkMark;
            }

            public bool CheckMark { get; }

            public string EntryId { get; }

            public string GlobalId { get; }

            public DateTime Start { get; }

            public DateTime SpanEnd { get; }
        }
    }
}
