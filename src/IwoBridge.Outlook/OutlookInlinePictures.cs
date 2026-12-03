using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using IwoBridge.Core.Sync;

namespace IwoBridge.Outlook
{
    /// <summary>В Outlook картинка в RTF может быть ссылкой на отдельное MAPI-вложение. Возвращаем DIB в исходную позицию текста.</summary>
    internal static class OutlookInlinePictures
    {
        private const int MaxRtfBytes = 16 * 1024 * 1024;
        private static readonly byte[] Placeholder = Encoding.ASCII.GetBytes("objattph");

        public static (byte[]? Rtf, IReadOnlyList<AttachmentContent> Files) Restore(
            byte[]? rtf, IReadOnlyList<AttachmentContent> files, string directory)
        {
            bool hasInline = files.Any(NeedsRestore);
            if (!hasInline && !files.Any(file => file.ContentId != null))
            {
                return (rtf, files);
            }

            if (rtf is null || !MapiRtf.TryGetDocument(rtf, out byte[] document) || document.Length > MaxRtfBytes)
            {
                if (hasInline) { throw CannotRestore(); }
                return (rtf, files);
            }

            byte[] original = document;
            (document, files) = OutlookRtfCidImages.Restore(document, files);
            if (!files.Any(NeedsRestore))
            {
                return (ReferenceEquals(original, document) ? rtf : document, files);
            }

            if (files.Any(file => NeedsRestore(file) && !file.RenderingPosition.HasValue)) { throw CannotRestore(); }

            // MAPI сопоставляет \objattph с вложениями по возрастающему PR_RENDERING_POSITION, а не по порядку Attachments.
            AttachmentContent[] rendered = files.Where(file => file.RenderingPosition.HasValue)
                .OrderBy(file => file.RenderingPosition!.Value).ToArray();
            IReadOnlyList<(int Start, int End)> slots = FindPlaceholders(document, rendered.Length);
            if (slots.Count != rendered.Length)
            {
                throw CannotRestore();
            }

            using var rewritten = new MemoryStream(document.Length);
            int cursor = 0;
            for (int i = 0; i < rendered.Length; i++)
            {
                if (i > 0 && rendered[i - 1].RenderingPosition == rendered[i].RenderingPosition)
                {
                    throw CannotRestore(); // Провайдер не дал однозначно установить порядок объектов.
                }

                AttachmentContent file = rendered[i];
                if (!NeedsRestore(file))
                {
                    continue; // Иконка обычного файла восстанавливается через Attachments.Add после записи тела.
                }

                (int start, int end) = slots[i];
                rewritten.Write(document, cursor, start - cursor);
                if (file.IsEmbeddedObject)
                {
                    OutlookDibPicture? picture = OutlookDibPicture.TryRead(file.Content, directory, i);
                    if (picture is null || rewritten.Length + document.Length - end + picture.RtfPayloadSize + 256 > MaxRtfBytes)
                    {
                        throw CannotRestore();
                    }
                    picture.WriteRtf(rewritten);
                }
                else if (rewritten.Length + document.Length - end + file.Content.LongLength * 2 + 256 > MaxRtfBytes
                    || !OutlookRtfRaster.TryWrite(rewritten, file.Content))
                {
                    throw CannotRestore();
                }

                cursor = end;
            }

            rewritten.Write(document, cursor, document.Length - cursor);
            return (rewritten.ToArray(), files.Where(file => !NeedsRestore(file)).ToArray());
        }

        private static bool NeedsRestore(AttachmentContent file) => file.IsInlinePicture || (file.IsEmbeddedObject && file.RenderingPosition.HasValue);

        internal static IReadOnlyList<(int Start, int End)> FindPlaceholders(byte[] document, int expected)
        {
            var result = new List<(int, int)>();
            for (int i = 0; i < document.Length; i++)
            {
                if (document[i] != '\\' || i == document.Length - 1)
                {
                    continue;
                }

                int start = i++;
                if (!IsLetter(document[i]))
                {
                    // Экранированный слеш, скобка или байт не являются началом команды.
                    if (document[i] == '\'' && document.Length - i >= 3) { i += 2; }
                    continue;
                }

                int word = i;
                while (i < document.Length && IsLetter(document[i])) { i++; }
                int length = i - word;
                if (length == 3 && document[word] == 'b' && document[word + 1] == 'i' && document[word + 2] == 'n')
                {
                    // \binN может содержать произвольные байты, включая ложные команды.
                    int data = i, bytes = 0;
                    while (i < document.Length && document[i] >= '0' && document[i] <= '9')
                    {
                        if (bytes > document.Length / 10) { throw CannotRestore(); }
                        bytes = bytes * 10 + document[i++] - '0';
                    }

                    if (i == data) { throw CannotRestore(); }
                    if (i < document.Length && document[i] == ' ') { i++; }
                    if (bytes > document.Length - i) { throw CannotRestore(); }
                    i += bytes - 1;
                    continue;
                }

                if (length == Placeholder.Length && Matches(document, word))
                {
                    if (i < document.Length && document[i] >= '0' && document[i] <= '9') { throw CannotRestore(); }
                    int end = i < document.Length && document[i] == ' ' ? i + 1 : i;
                    result.Add((start, end));
                    if (result.Count > expected) { throw CannotRestore(); }
                }

                i--;
            }

            return result;
        }

        private static bool IsLetter(byte value) => (value >= 'a' && value <= 'z') || (value >= 'A' && value <= 'Z');

        private static bool Matches(byte[] document, int offset)
        {
            for (int i = 0; i < Placeholder.Length; i++)
            {
                if (document[offset + i] != Placeholder[i]) { return false; }
            }

            return true;
        }

        private static NotSupportedException CannotRestore() => new NotSupportedException(
            "Не удалось однозначно восстановить встроенный рисунок или OLE-объект Outlook. Прежняя копия не заменена.");
    }
}
