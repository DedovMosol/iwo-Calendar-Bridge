using System;
using System.Collections.Generic;
using System.Linq;

namespace IwoBridge.Core.Sync
{
    /// <summary>Не разрешает записать частично прочитанные файлы или байты, которые уже не совпадают с предпросмотром.</summary>
    public static class AttachmentSnapshot
    {
        public static IReadOnlyList<AttachmentContent> RequireMatch(
            IReadOnlyList<SyncAttachment> expected, IReadOnlyList<AttachmentContent> actual)
        {
            if (expected.Count != actual.Count)
            {
                throw Changed();
            }

            var byName = actual.ToLookup(file => file.Name, StringComparer.Ordinal);
            foreach (IGrouping<string, SyncAttachment> group in expected.GroupBy(file => file.Name, StringComparer.Ordinal))
            {
                AttachmentContent[] files = byName[group.Key].ToArray();
                if (files.Length != group.Count())
                {
                    throw Changed();
                }

                // Outlook Size не равен размеру сохранённого MSG. Сверяем длину только там, где хеш уже был по байтам.
                var known = group.Where(file => file.ContentSha256.Length > 0).ToArray();
                if (known.Length == 0)
                {
                    continue;
                }

                var available = files.Select(file => (Length: file.Content.LongLength, Hash: MapiRtf.Fingerprint(file.Content))).ToList();
                foreach (SyncAttachment file in known)
                {
                    if (!available.Remove((file.Length, file.ContentSha256)))
                    {
                        throw Changed();
                    }
                }
            }

            return actual;
        }

        private static InvalidOperationException Changed() => new InvalidOperationException(
            "Вложения не прочитаны целиком или изменились после предпросмотра. Постройте новый предпросмотр; прежняя копия не изменена.");
    }
}
