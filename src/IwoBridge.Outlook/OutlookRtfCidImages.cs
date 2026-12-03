using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using IwoBridge.Core.Sync;

namespace IwoBridge.Outlook
{
    /// <summary>Восстановление ссылок img src=cid в HTML, инкапсулированном Outlook в RTF. HTML не запускаем и не загружаем его URL.</summary>
    internal static class OutlookRtfCidImages
    {
        private static readonly Encoding ByteText = Encoding.GetEncoding(28591);
        private static readonly TimeSpan MatchTimeout = TimeSpan.FromSeconds(1);
        private static readonly Regex ImageTag = new Regex(@"\{\\\*\\m?htmltag[0-9]*\s+(?<tag><img\b[^{}<>]*>)\s*\}", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, MatchTimeout);
        private static readonly Regex AnyImageTag = new Regex(@"<img\b[^<>]*>", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, MatchTimeout);
        private static readonly Regex Src = new Regex(@"\s+src\s*=\s*(?:""(?<url>[^""]+)""|'(?<url>[^']+)'|(?<url>[^\s>]+))", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, MatchTimeout);
        private static readonly Regex FromHtml = new Regex(@"(?<!\\)\\fromhtml1(?![a-z0-9]) ?", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, MatchTimeout);
        private static readonly Regex Width = Dimension("width");
        private static readonly Regex Height = Dimension("height");
        private const int MaxBodyBytes = 16 * 1024 * 1024;

        public static (byte[] Document, IReadOnlyList<AttachmentContent> Files) Restore(byte[] document, IReadOnlyList<AttachmentContent> files)
        {
            if (!files.Any(f => f.ContentId != null) || document.Length > MaxBodyBytes)
            {
                return (document, files);
            }

            // ISO-8859-1 сохраняет байты и индексы RTF. Не декодируем весь документ на языке ОС.
            string rtf = ByteText.GetString(document);
            MatchCollection encoding = FromHtml.Matches(rtf);
            if (encoding.Count == 0 || rtf.IndexOf("cid:", StringComparison.OrdinalIgnoreCase) < 0)
            {
                return (document, files);
            }

            var consumed = new HashSet<AttachmentContent>();
            using var output = new MemoryStream(document.Length);
            int cursor = 0, restored = 0;
            Match header = encoding[0];
            if (encoding.Count != 1) { throw Unconfirmed(); }
            int references = AnyImageTag.Matches(rtf).Cast<Match>().Count(tag => ReadCid(tag.Value) != null);
            foreach (Match entry in ImageTag.Matches(rtf))
            {
                string tag = entry.Groups["tag"].Value;
                string? cid = ReadCid(tag);
                if (cid is null) { continue; }
                if (entry.Index <= header.Index) { throw Unconfirmed(); }
                AttachmentContent[] matching = files.Where(f => cid != null && string.Equals(f.ContentId, cid, StringComparison.Ordinal)).Take(2).ToArray();
                if (matching.Length != 1 || matching[0].IsEmbeddedObject) { throw Unconfirmed(); }
                if (cursor == 0)
                {
                    // Исключаем повторное извлечение HTML: отображаем сохранённое представление RTF с восстановленными pict.
                    output.Write(document, 0, header.Index);
                    cursor = header.Index + header.Length;
                }
                AttachmentContent file = matching[0];
                if (output.Length + document.Length - cursor + file.Content.LongLength * 2 + 256 > MaxBodyBytes)
                {
                    throw Unconfirmed();
                }
                output.Write(document, cursor, entry.Index - cursor);
                if (!OutlookRtfRaster.TryWrite(output, file.Content, ReadDimension(Width, tag), ReadDimension(Height, tag)))
                {
                    throw Unconfirmed();
                }
                consumed.Add(file);
                restored++;
                cursor = entry.Index + entry.Length;
            }

            if (references != restored) { throw Unconfirmed(); }
            if (restored == 0) { return (document, files); }
            output.Write(document, cursor, document.Length - cursor);
            return (output.ToArray(), files.Where(file => !consumed.Contains(file)).ToArray());
        }

        private static string? ReadCid(string tag)
        {
            Match src = Src.Match(tag);
            if (!src.Success) { return null; }
            string url = WebUtility.HtmlDecode(src.Groups["url"].Value);
            return url.StartsWith("cid:", StringComparison.OrdinalIgnoreCase)
                ? OutlookSource.NormalizeContentId(Uri.UnescapeDataString(url.Substring(4))) : null;
        }

        private static Regex Dimension(string property) => new Regex(@"\s+" + property + @"\s*=\s*[""']?(?<value>[0-9]{1,5})(?=[""'\s>])",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, MatchTimeout);

        private static int? ReadDimension(Regex expression, string tag)
        {
            Match match = expression.Match(tag);
            return match.Success && int.TryParse(match.Groups["value"].Value, out int value) ? value : (int?)null;
        }

        private static InvalidOperationException Unconfirmed() => new InvalidOperationException(
            "Не удалось восстановить ссылку на картинку CID внутри описания. Прежняя копия не заменена.");
    }
}
