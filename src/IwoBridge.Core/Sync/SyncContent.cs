using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using IwoBridge.Core.Time;

namespace IwoBridge.Core.Sync
{
    /// <summary>
    /// Вложение события — для отпечатка содержимого и для переноса: имя, размер и (если известен) SHA-256 содержимого.
    /// Содержимое для отпечатка не нужно: при чтении источника хватает имени и размера, а сами байты
    /// читаются только для событий, которые действительно копируются (<see cref="ISourceCalendar.LoadAttachmentsAsync"/>).
    /// </summary>
    public sealed class SyncAttachment
    {
        /// <param name="contentSha256">SHA-256 содержимого; <c>null</c> — неизвестен (в отпечаток не входит).</param>
        public SyncAttachment(string name, long length, string? contentSha256 = null)
        {
            Name = name ?? string.Empty;
            Length = length >= 0 ? length : throw new ArgumentOutOfRangeException(nameof(length));
            ContentSha256 = (contentSha256 ?? string.Empty).ToUpperInvariant();
        }

        public string Name { get; }

        public long Length { get; }

        /// <summary>SHA-256 содержимого в верхнем регистре; пусто — неизвестен.</summary>
        public string ContentSha256 { get; }
    }

    /// <summary>Содержимое вложения для записи в копию.</summary>
    public sealed class AttachmentContent
    {
        /// <param name="contentId">
        /// Идентификатор картинки, вставленной в HTML-описание (ссылка <c>cid:</c>); <c>null</c> — обычное вложение.
        /// </param>
        /// <param name="renderingPosition">Позиция файла в RTF (с нуля); <c>null</c> — без позиции.</param>
        /// <param name="isEmbeddedObject">Файл содержит исходный встроенный объект, а не обычное вложение.</param>
        /// <param name="isInlinePicture">Источник указал, что CID используется внутри оформления, а не только как метка файла.</param>
        public AttachmentContent(string name, byte[] content, string? contentId = null, int? renderingPosition = null,
            bool isEmbeddedObject = false, bool isInlinePicture = false)
        {
            Name = string.IsNullOrWhiteSpace(name) ? "attachment" : name;
            Content = content ?? throw new ArgumentNullException(nameof(content));
            ContentId = string.IsNullOrEmpty(contentId) ? null : contentId;
            RenderingPosition = renderingPosition >= 0 ? renderingPosition : null;
            IsEmbeddedObject = isEmbeddedObject;
            IsInlinePicture = isInlinePicture;
        }

        public string? ContentId { get; }

        public bool IsInlinePicture { get; }

        public bool IsEmbeddedObject { get; }

        public int? RenderingPosition { get; }

        public string Name { get; }

        public byte[] Content { get; }
    }

    /// <summary>
    /// То, что переносится в копию и потому решает, «изменилось ли событие». Заполняет адаптер источника (Outlook);
    /// отпечаток <see cref="Hash"/> записывается в копию (свойство <c>IwoBridgeContentHash</c>) и при следующей
    /// синхронизации сравнивается с отпечатком источника — так изменение видно без чтения содержимого копии.
    ///
    /// Чего здесь нет намеренно: служебных полей Outlook (время изменения, ChangeKey, счётчики) — они меняются без
    /// изменения смысла и вызывали бы лишние перезаписи; участников и ответов — встречи копируются как простые
    /// события (без приглашений).
    /// </summary>
    public sealed class SyncContent
    {
        /// <summary>Версия правила отпечатка. Меняется — все копии один раз перезаписываются (это ожидаемо).</summary>
        public const string HashVersion = "v1";

        public SyncContent(
            string? subject,
            string? location,
            string? body,
            DateTime startUtc,
            DateTime endUtc,
            bool isAllDay,
            string? busyStatus = null,
            string? recurrence = null,
            IEnumerable<string>? exceptions = null,
            IEnumerable<SyncAttachment>? attachments = null,
            string? sensitivity = null,
            string? richBody = null,
            IEnumerable<string>? categories = null,
            bool bodyIsHtml = false)
        {
            BodyIsHtml = bodyIsHtml;
            RichBody = richBody ?? string.Empty;
            Categories = EventCategories.Ordered(EventCategories.Normalize(categories)).ToArray();
            Subject = subject ?? string.Empty;
            Location = location ?? string.Empty;
            Body = NormalizeBody(body);
            StartUtc = TimeMapper.ToUtc(startUtc);
            EndUtc = TimeMapper.ToUtc(endUtc);
            IsAllDay = isAllDay;
            BusyStatus = busyStatus ?? string.Empty;
            Sensitivity = sensitivity ?? string.Empty;
            Recurrence = recurrence ?? string.Empty;

            // Порядок исключений и вложений в Outlook не гарантирован — для отпечатка он не важен.
            Exceptions = (exceptions ?? Array.Empty<string>()).Select(e => e ?? string.Empty).OrderBy(e => e, StringComparer.Ordinal).ToArray();
            Attachments = (attachments ?? Array.Empty<SyncAttachment>())
                .OrderBy(a => a.Name, StringComparer.Ordinal)
                .ThenBy(a => a.ContentSha256, StringComparer.Ordinal)
                .ThenBy(a => a.Length) // два вложения с одним именем: порядок не должен менять отпечаток
                .ToArray();
        }

        public string Subject { get; }

        public string Location { get; }

        /// <summary>Текст описания: переводы строк приведены к \n, пробелы в концах строк и текста убраны.</summary>
        public string Body { get; }

        private bool BodyIsHtml { get; }

        public DateTime StartUtc { get; }

        public DateTime EndUtc { get; }

        public bool IsAllDay { get; }

        /// <summary>Занятость («занят», «под вопросом»…) — строкой адаптера.</summary>
        public string BusyStatus { get; }

        /// <summary>
        /// Конфиденциальность («обычное», «личное»…) — строкой адаптера: от неё зависит, что переносится в копию,
        /// поэтому её смена — тоже изменение. Напоминаний здесь нет: на копиях они выключены.
        /// </summary>
        public string Sensitivity { get; }

        /// <summary>Правило повторения в каноническом виде адаптера; пусто — одиночное событие.</summary>
        public string Recurrence { get; }

        /// <summary>Исключения серии (изменённые и удалённые повторения) в каноническом виде адаптера.</summary>
        public IReadOnlyList<string> Exceptions { get; }

        public IReadOnlyList<SyncAttachment> Attachments { get; }

        /// <summary>
        /// Отпечаток описания с оформлением (RTF, <see cref="MapiRtf.Fingerprint"/>); пусто — описание только текстом.
        /// В отпечаток события входит, только если задан: у событий без оформления отпечаток прежний.
        /// </summary>
        public string RichBody { get; }

        /// <summary>
        /// Категории события (<see cref="EventCategories"/>) в порядке для отпечатка. Как и <see cref="RichBody"/>, входят
        /// в отпечаток, только если есть: у событий без категорий отпечаток прежний.
        /// </summary>
        public IReadOnlyList<string> Categories { get; }

        /// <summary>
        /// Отпечаток: «v1:» + SHA-256 (шестнадцатеричный) канонической записи полей. Каждое поле записывается с
        /// длиной впереди — разные наборы полей не могут дать одну запись («ab»+«c» ≠ «a»+«bc»).
        /// </summary>
        public string Hash
        {
            get
            {
                // Тот же UTF-8 и длины полей v1, но без копии всего описания в StringBuilder и большом массиве байтов.
                using (var sha = SHA256.Create())
                {
                    byte[] digest;
                    if (Body.Length <= 4096 && Exceptions.Count == 0 && Subject.Length <= 1024 && Location.Length <= 1024
                        && Attachments.Count <= 4 && Categories.Count <= 4)
                    {
                        // Для обычного события не заводим буферы потокового кодировщика.
                        using (var text = new StringWriter(CultureInfo.InvariantCulture))
                        {
                            WriteFields(text);
                            digest = sha.ComputeHash(Utf8NoBom.GetBytes(text.ToString()));
                        }
                    }
                    else
                    {
                        using (var stream = new CryptoStream(Stream.Null, sha, CryptoStreamMode.Write))
                        {
                            using (var text = new StreamWriter(stream, Utf8NoBom, 4096, leaveOpen: true))
                            {
                                WriteFields(text);
                            }

                            stream.FlushFinalBlock();
                            digest = sha.Hash;
                        }
                    }

                    return HashVersion + ":" + string.Concat(digest.Select(b => b.ToString("X2", CultureInfo.InvariantCulture)));
                }
            }
        }

        private static readonly Encoding Utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

        private void WriteFields(TextWriter text)
        {
            Field(text, Subject);
            Field(text, Location);
            Field(text, Body);
            Field(text, StartUtc.Ticks.ToString(CultureInfo.InvariantCulture));
            Field(text, EndUtc.Ticks.ToString(CultureInfo.InvariantCulture));
            Field(text, IsAllDay ? "1" : "0");
            Field(text, BusyStatus);
            Field(text, Sensitivity);
            Field(text, Recurrence);
            Field(text, Exceptions.Count.ToString(CultureInfo.InvariantCulture));
            foreach (string exception in Exceptions)
            {
                Field(text, exception);
            }

            Field(text, Attachments.Count.ToString(CultureInfo.InvariantCulture));
            foreach (SyncAttachment attachment in Attachments)
            {
                Field(text, attachment.Name);
                Field(text, attachment.Length.ToString(CultureInfo.InvariantCulture));
                Field(text, attachment.ContentSha256);
            }

            if (BodyIsHtml)
            {
                Field(text, "html");
            }

            if (RichBody.Length > 0)
            {
                Field(text, "rtf");
                Field(text, RichBody);
            }

            if (Categories.Count > 0)
            {
                Field(text, "categories");
                Field(text, Categories.Count.ToString(CultureInfo.InvariantCulture));
                foreach (string category in Categories)
                {
                    Field(text, category);
                }
            }
        }

        private static void Field(TextWriter text, string value)
        {
            text.Write(value.Length.ToString(CultureInfo.InvariantCulture));
            text.Write(':');
            text.Write(value);
            text.Write(';');
        }

        private static string NormalizeBody(string? body)
        {
            if (string.IsNullOrEmpty(body))
            {
                return string.Empty;
            }

            string[] lines = body!.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
            return string.Join("\n", lines.Select(l => l.TrimEnd())).TrimEnd();
        }
    }
}
