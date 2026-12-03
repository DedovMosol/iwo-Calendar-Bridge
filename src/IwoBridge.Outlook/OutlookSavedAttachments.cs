using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using IwoBridge.Core.Sync;

namespace IwoBridge.Outlook
{
    /// <summary>Количество вложений недостаточно: встроенный рисунок может занять место потерянного файла.</summary>
    internal static class OutlookSavedAttachments
    {
        public static void RequireMatch(object item, IReadOnlyList<AttachmentContent> expected, string directory)
        {
            var missing = expected.GroupBy(file => file.Name, StringComparer.Ordinal)
                .ToDictionary(group => group.Key, group => group.ToList(), StringComparer.Ordinal);
            string readback = Path.Combine(directory, "verify-attachment");
            int matched = 0, total = 0, matchingNames = 0, differentBytes = 0, differentCid = 0;
            var buffer = new byte[64 * 1024];
            dynamic attachments = ((dynamic)item).Attachments;
            try
            {
                total = (int)attachments.Count;
                for (int i = 1; i <= total && matched < expected.Count; i++)
                {
                    dynamic attachment = attachments.Item(i);
                    try
                    {
                        int type = (int)attachment.Type;
                        if (!OutlookSource.IsCopied(type))
                        {
                            continue;
                        }

                        string name = OutlookSource.ReadAttachmentName((object)attachment, type);
                        if (!missing.TryGetValue(name, out List<AttachmentContent>? candidates))
                        {
                            continue;
                        }

                        matchingNames++;
                        string? cid = candidates.Any(file => file.ContentId != null)
                            ? OutlookSource.TryContentId((object)attachment) : null;
                        bool equalBytes = false, verified = false;
                        using (Stream stream = OpenSavedPayload((object)attachment, name, type, readback))
                        {
                            for (int j = 0; j < candidates.Count; j++)
                            {
                                AttachmentContent candidate = candidates[j];
                                if (!SameBytes(stream, candidate.Content, buffer)) { continue; }
                                equalBytes = true;
                                if (candidate.ContentId != null && !string.Equals(candidate.ContentId, cid, StringComparison.Ordinal)) { continue; }
                                candidates.RemoveAt(j);
                                matched++;
                                verified = true;
                                if (candidates.Count == 0) { missing.Remove(name); }
                                break;
                            }
                        }

                        if (!verified)
                        {
                            if (equalBytes) { differentCid++; }
                            else { differentBytes++; }
                        }
                    }
                    finally
                    {
                        Com.Release((object)attachment);
                        if (File.Exists(readback)) { File.Delete(readback); }
                        StaWorker.Touch();
                    }
                }
            }
            finally
            {
                Com.Release((object)attachments);
            }

            if (matched != expected.Count)
            {
                throw new InvalidOperationException($"Outlook подтвердил {matched} вложений из {expected.Count}. "
                    + $"Всего в копии: {total}; с ожидаемым именем: {matchingNames}; другое содержимое: {differentBytes}; другой CID: {differentCid}. Копия не заменена.");
            }
        }

        private static Stream OpenSavedPayload(object attachment, string name, int type, string readback)
        {
            // У файлового MSG SaveAsFile иногда отдаёт кеш временного файла, а не поток из хранилища Outlook.
            // PR_ATTACH_DATA_BIN — фактически сохранённые байты olByValue; родительское событие уже сохранилось.
            if (type == 1 && name.EndsWith(".msg", StringComparison.OrdinalIgnoreCase)
                && OutlookProperties.ReadOptional(attachment, OutlookProperties.AttachmentData) is byte[] bytes)
            {
                return new MemoryStream(bytes, writable: false);
            }

            ((dynamic)attachment).SaveAsFile(readback);
            return File.OpenRead(readback);
        }

        private static bool SameBytes(Stream stream, byte[] expected, byte[] buffer)
        {
            if (stream.Length != expected.LongLength)
            {
                return false;
            }

            stream.Position = 0;
            int offset = 0;
            while (offset < expected.Length)
            {
                int count = stream.Read(buffer, 0, Math.Min(buffer.Length, expected.Length - offset));
                if (count == 0) { return false; }
                for (int i = 0; i < count; i++)
                {
                    if (buffer[i] != expected[offset + i]) { return false; }
                }

                offset += count;
                StaWorker.Touch();
            }

            return true;
        }
    }
}
