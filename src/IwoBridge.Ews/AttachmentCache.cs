using System;
using System.Collections.Generic;
using IwoBridge.Core.Sync;

namespace IwoBridge.Ews
{
    /// <summary>Небольшой кэш байтов, уже прочитанных для отпечатка. При нехватке места запись их дочитает с сервера.</summary>
    internal sealed class AttachmentCache
    {
        internal const long DefaultByteBudget = 16L * 1024 * 1024;
        private const int MaxEntries = 128;
        private readonly long _budget;
        private readonly Dictionary<string, (IReadOnlyList<AttachmentContent> Files, long Bytes)> _entries =
            new Dictionary<string, (IReadOnlyList<AttachmentContent>, long)>(StringComparer.Ordinal);
        private long _bytes;

        // Доступ сериализует владелец кэша вместе с идентификаторами прочитанного снимка.
        public AttachmentCache(long budget = DefaultByteBudget) => _budget = budget;

        public void Remember(string id, IReadOnlyList<AttachmentContent> files)
        {
            Take(id);
            if (files.Count == 0 || _entries.Count >= MaxEntries)
            {
                return;
            }

            long size = 0;
            foreach (AttachmentContent file in files)
            {
                size += file.Content.LongLength + 64L + 2L * (file.Name.Length + (long)(file.ContentId?.Length ?? 0));
                if (size > _budget - _bytes)
                {
                    return;
                }
            }

            _entries.Add(id, (files, size));
            _bytes += size;
        }

        public IReadOnlyList<AttachmentContent>? Find(string id) => _entries.TryGetValue(id, out var entry) ? entry.Files : null;

        public IReadOnlyList<AttachmentContent>? Take(string id)
        {
            if (_entries.TryGetValue(id, out var entry))
            {
                _entries.Remove(id);
                _bytes -= entry.Bytes;
                return entry.Files;
            }

            return null;
        }

        public void Clear()
        {
            _entries.Clear();
            _bytes = 0;
        }
    }
}
