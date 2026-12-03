using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using IwoBridge.Core.Errors;
using IwoBridge.Core.Model;
using IwoBridge.Core.Sync;
using IwoBridge.Core.Time;

namespace IwoBridge.Outlook
{
    /// <summary>Приёмник Outlook: один снимок таблицы на предпросмотр; при записи сверяем метки повторно.</summary>
    internal sealed class OutlookCopyTarget : IRecreatingCopyTarget
    {
        private static readonly string[] Metadata =
        {
            OutlookProperties.SourceId, OutlookProperties.ContentHash, OutlookProperties.SourceFolder, OutlookProperties.SeriesEndUtc,
        };
        private static readonly string[] Columns = new[] { "EntryID", "Subject", OutlookProperties.Start, OutlookProperties.End, OutlookProperties.Recurring, OutlookProperties.LastModified }
            .Concat(Metadata.Select(OutlookProperties.UnicodeColumn)).ToArray();
        private const int MetadataStart = 6;

        private readonly OutlookSession _session;
        private readonly OutlookCalendarRef _source;
        private readonly OutlookCalendarRef _target;
        private Snapshot? _snapshot;
        // Только в потоке Outlook: свежие метки перед первой записью серии и все попытки в этом плане.
        private HashSet<string>? _seriesCreateFence;

        public OutlookCopyTarget(OutlookSession session, OutlookCalendarRef source, OutlookCalendarRef target)
        {
            _session = session;
            _source = source;
            _target = target;
        }

        public Task<IReadOnlyList<BridgeCopy>> ReadCopiesAsync(CancellationToken cancellationToken) =>
            _session.RunAsync<IReadOnlyList<BridgeCopy>>(ns => InTarget((object)ns, (n, folder) =>
            {
                _snapshot = null;
                Snapshot snapshot = Scan(n, folder, cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
                _snapshot = snapshot;
                _seriesCreateFence = null;
                return snapshot.Copies.Values.Select(row => row.Copy).ToArray();
            }), cancellationToken);

        public Task<IReadOnlyList<OwnEvent>> ReadOwnEventsAsync(DateTime windowStartUtc, DateTime windowEndUtc, CancellationToken cancellationToken) =>
            _session.RunAsync<IReadOnlyList<OwnEvent>>(ns => InTarget((object)ns, (n, folder) =>
            {
                Snapshot scan = _snapshot ?? Scan(n, folder, cancellationToken);
                return scan.Own.Where(item => item.Kind == ItemKind.RecurringMaster
                    || TimeWindow.Overlaps(item.StartUtc, item.EndUtc, windowStartUtc, windowEndUtc)).ToArray();
            }), cancellationToken);

        public Task<IReadOnlyList<string>> CreateAsync(SourceItem item, IReadOnlyList<AttachmentContent> attachments,
            DateTime windowStartUtc, IReadOnlyDictionary<long, IReadOnlyList<AttachmentContent>> occurrenceAttachments, CancellationToken cancellationToken) =>
            WriteAsync(null, item, attachments, windowStartUtc, occurrenceAttachments, cancellationToken);

        public async Task<IReadOnlyList<string>> UpdateAsync(string copyItemId, SourceItem item, IReadOnlyList<AttachmentContent> attachments,
            DateTime windowStartUtc, IReadOnlyDictionary<long, IReadOnlyList<AttachmentContent>> occurrenceAttachments, CancellationToken cancellationToken)
        {
            if (await TryUpdatePlainInPlaceAsync(copyItemId, item, cancellationToken).ConfigureAwait(false))
            {
                return Array.Empty<string>();
            }

            return await WriteAsync(copyItemId, item, attachments, windowStartUtc, occurrenceAttachments, cancellationToken).ConfigureAwait(false);
        }

        /// <summary>Обычное сохранение той же копии без создания и удаления элемента. Тяжёлое содержимое не меняем.</summary>
        public Task<bool> TryUpdatePlainInPlaceAsync(string copyItemId, SourceItem item, CancellationToken cancellationToken)
        {
            if (item.Recurrence != null || item.Attachments.Count != 0 || item.BodyIsHtml || item.RtfCompressed != null)
            {
                return Task.FromResult(false);
            }

            return _session.RunWriteAsync(ns => InTarget((object)ns, (n, folder) =>
            {
                dynamic appointment = OpenCopy(n, folder, copyItemId, item.SourceId);
                try
                {
                    return OutlookAppointmentWriter.TrySavePlainFields((object)appointment, item, _source.EntryId);
                }
                finally
                {
                    Com.Release((object)appointment);
                }
            }), cancellationToken);
        }

        public Task<IReadOnlyList<string>> RecreateAsync(string copyItemId, SourceItem item, IReadOnlyList<AttachmentContent> attachments,
            DateTime windowStartUtc, IReadOnlyDictionary<long, IReadOnlyList<AttachmentContent>> occurrenceAttachments, CancellationToken cancellationToken) =>
            WriteAsync(copyItemId, item, attachments, windowStartUtc, occurrenceAttachments, cancellationToken);

        private Task<IReadOnlyList<string>> WriteAsync(string? previousId, SourceItem item, IReadOnlyList<AttachmentContent> attachments,
            DateTime windowStartUtc, IReadOnlyDictionary<long, IReadOnlyList<AttachmentContent>> occurrenceAttachments, CancellationToken cancellationToken) =>
            _session.RunWriteAsync<IReadOnlyList<string>>(ns => InTarget((object)ns, (n, folder) =>
            {
                if (previousId != null)
                {
                    Com.Release(OpenCopy(n, folder, previousId, item.SourceId));
                }
                else if (item.Kind == ItemKind.RecurringMaster)
                {
                    // Один свежий снимок на весь прогон, а не обход тысяч строк на каждую серию.
                    _seriesCreateFence ??= new HashSet<string>(Scan(n, folder, cancellationToken).Copies.Values.Select(row => row.Copy.SourceId),
                        StringComparer.Ordinal);
                    if (!_seriesCreateFence.Add(item.SourceId))
                    {
                        throw new OutlookCopyConflictException("Копия серии уже существует или её запись уже начата. Постройте новый предпросмотр; дубль не создан.");
                    }
                }

                OutlookAppointmentWriter.Create(n, folder, item, attachments, windowStartUtc, occurrenceAttachments, _source.EntryId);
                if (previousId != null)
                {
                    Delete(n, folder, previousId);
                }

                return Array.Empty<string>();
            }), cancellationToken);

        public Task DeleteAsync(string copyItemId, CancellationToken cancellationToken) =>
            _session.RunWriteAsync(ns => InTarget((object)ns, (n, folder) =>
            {
                Delete(n, folder, copyItemId);
                return true;
            }), cancellationToken);

        private T InTarget<T>(object ns, Func<object, object, T> visit)
        {
            dynamic? target = null, source = null;
            try
            {
                target = OutlookSession.OpenFolder(ns, _target);
                source = OutlookSession.OpenFolder(ns, _source);
                string actualFrom = (string)source.EntryID, actualTo = (string)target.EntryID;
                if (OutlookSession.SameFolder(ns, actualFrom, actualTo))
                {
                    throw new OutlookCopyConflictException("Источник и приёмник — один календарь Outlook. Выберите другую папку.");
                }

                if (!OutlookSession.SameFolder(ns, _source.EntryId, actualFrom) || !OutlookSession.SameFolder(ns, _target.EntryId, actualTo))
                {
                    throw new OutlookCopyConflictException("Outlook открыл другую папку. Снова выберите источник и приёмник.");
                }

                return visit(ns, (object)target);
            }
            finally
            {
                Com.Release(source);
                Com.Release(target);
            }
        }

        private Snapshot Scan(object ns, object folder, CancellationToken ct)
        {
            string store = (string)((dynamic)folder).StoreID;
            var snapshot = new Snapshot();
            var knownScopes = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
            OutlookCalendarTable.Visit(folder, Columns, requiredCount: MetadataStart - 1, ct, (_, values, available) =>
            {
                if (!(values[0] is string id) || id.Length == 0)
                {
                    throw new InvalidOperationException("Outlook не вернул идентификатор события приёмника.");
                }

                // Старый провайдер может не отдавать метки в таблице. Без проверки нельзя принять копию за чужое событие.
                if (!available[MetadataStart] || (values[MetadataStart] is string && MetadataUnavailable(available)))
                {
                    object appointment = ((dynamic)ns).GetItemFromID(id, store);
                    try
                    {
                        if (!available[MetadataStart])
                        {
                            values[MetadataStart] = OutlookProperties.ReadOptional(appointment, Metadata[0]);
                        }

                        if (values[MetadataStart] is string)
                        {
                            for (int i = 1; i < Metadata.Length; i++)
                            {
                                if (!available[MetadataStart + i])
                                {
                                    values[MetadataStart + i] = OutlookProperties.ReadOptional(appointment, Metadata[i]);
                                }
                            }
                        }
                    }
                    finally
                    {
                        Com.Release(appointment);
                    }
                }

                string? sourceId = values[6] as string;
                string? scope = values[8] as string;
                bool belongs = false;
                if (!string.IsNullOrEmpty(scope) && !knownScopes.TryGetValue(scope!, out belongs))
                {
                    belongs = OutlookSession.SameFolder(ns, _source.EntryId, scope!);
                    knownScopes.Add(scope!, belongs);
                }
                bool marked = !string.IsNullOrEmpty(sourceId) && (belongs || string.IsNullOrEmpty(scope));
                if (!(values[2] is DateTime s) || !(values[3] is DateTime e) || e < s)
                {
                    if (marked)
                    {
                        throw new InvalidOperationException("Не прочитаны даты копии Outlook. План не построен, чтобы не создать дубль.");
                    }

                    return;
                }

                DateTime start = TimeMapper.ToUtc(s), end = TimeMapper.ToUtc(e);
                bool recurring = values[4] is bool b && b;
                ItemKind kind = recurring ? ItemKind.RecurringMaster : ItemKind.Single;
                string? subject = values[1] as string;
                if (!marked)
                {
                    snapshot.Own.Add(new OwnEvent(subject, start, end, kind));
                    return;
                }

                DateTime? seriesEnd = EndUtc(values[9] as string);
                var copy = new BridgeCopy(id, sourceId!, kind, start, recurring ? seriesEnd ?? DateTime.MaxValue : end,
                    values[7] as string, subject, canDeleteWhenMissing: belongs && (!recurring || seriesEnd.HasValue));
                snapshot.Copies.Add(id, (copy, scope, values[5] as DateTime?));
            });
            return snapshot;
        }

        private static bool MetadataUnavailable(bool[] columns)
        {
            for (int i = MetadataStart + 1; i < columns.Length; i++)
            {
                if (!columns[i]) { return true; }
            }

            return false;
        }

        internal static DateTime? EndUtc(string? value) => long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out long ticks)
            && ticks >= DateTime.MinValue.Ticks && ticks <= DateTime.MaxValue.Ticks ? new DateTime(ticks, DateTimeKind.Utc) : (DateTime?)null;

        private static bool BelongsTo(string source, string? scope) => string.Equals(source, scope, StringComparison.OrdinalIgnoreCase);

        private void Delete(object ns, object folder, string id)
        {
            dynamic item = OpenCopy(ns, folder, id);
            try
            {
                OperationStep.Run("Outlook Delete: перенос прежней копии в «Удалённые»", () => { item.Delete(); });
            }
            finally
            {
                Com.Release(item);
            }
        }

        private object OpenCopy(object ns, object folder, string id, string? sourceId = null)
        {
            if (_snapshot == null || !_snapshot.Copies.TryGetValue(id, out var row)
                || (sourceId != null && !string.Equals(sourceId, row.Copy.SourceId, StringComparison.Ordinal)))
            {
                throw Changed();
            }

            dynamic appointment = ((dynamic)ns).GetItemFromID(id, ((dynamic)folder).StoreID);
            dynamic? parent = null;
            bool accepted = false;
            try
            {
                parent = appointment.Parent;
                accepted = OutlookSession.SameFolder(ns, (string)parent.EntryID, (string)((dynamic)folder).EntryID)
                    && MatchesCopy(row.Copy,
                        OutlookProperties.ReadOptional((object)appointment, OutlookProperties.SourceId) as string,
                        OutlookProperties.ReadOptional((object)appointment, OutlookProperties.ContentHash) as string,
                        (int)appointment.MeetingStatus)
                    && BelongsTo(row.Scope ?? string.Empty, OutlookProperties.ReadOptional((object)appointment, OutlookProperties.SourceFolder) as string ?? string.Empty)
                    && (!row.Modified.HasValue || OutlookProperties.ReadOptional((object)appointment, OutlookProperties.LastModified) is DateTime when
                        && when.Ticks == row.Modified.Value.Ticks);
                return accepted ? (object)appointment : throw Changed();
            }
            finally
            {
                Com.Release(parent);
                if (!accepted) { Com.Release(appointment); }
            }
        }

        internal static bool MatchesCopy(BridgeCopy planned, string? sourceId, string? hash, int meetingStatus) =>
            meetingStatus == 0 && string.Equals(planned.SourceId, sourceId, StringComparison.Ordinal)
            && string.Equals(planned.ContentHash, string.IsNullOrEmpty(hash) ? null : hash, StringComparison.Ordinal);

        private static OutlookCopyConflictException Changed() => new OutlookCopyConflictException(
            "Копия Outlook изменилась или переместилась после предпросмотра. Перечитайте календарь; прежняя копия не удалена.");

        private sealed class Snapshot
        {
            public Dictionary<string, (BridgeCopy Copy, string? Scope, DateTime? Modified)> Copies { get; } =
                new Dictionary<string, (BridgeCopy, string?, DateTime?)>(StringComparer.OrdinalIgnoreCase);
            public List<OwnEvent> Own { get; } = new List<OwnEvent>();
        }
    }

    public sealed class OutlookCopyConflictException : InvalidOperationException
    {
        internal OutlookCopyConflictException(string message) : base(message) { }
    }
}
