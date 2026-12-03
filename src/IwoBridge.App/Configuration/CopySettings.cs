using System;
using System.IO;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Text;
using System.Xml;
using IwoBridge.Core.Sync;
using IwoBridge.Core.Time;

namespace IwoBridge.App.Configuration
{
    /// <summary>
    /// Что и как копировать — запоминается между запусками (<c>config\copy.json</c>), чтобы автокопирование продолжалось
    /// после перезапуска программы или Windows. Учётных данных здесь нет: они в подключениях.
    /// Период автокопирования — скользящий: столько-то дней назад и вперёд от текущей даты.
    /// </summary>
    public sealed class CopySettings
    {
        /// <summary>Допустимые интервалы автокопирования, минуты.</summary>
        public static readonly int[] Intervals = { 5, 15, 30, 60, 120, 240, 480, 1440 };

        public const int MaxDays = 3660;

        public CopySettings(
            bool fromOutlook = true,
            string? outlookCalendar = null,
            PrivateEvents privateEvents = PrivateEvents.HideDetails,
            bool autoCopy = false,
            int intervalMinutes = 30,
            int daysBack = 30,
            int daysForward = 92,
            string? outlookOwner = null,
            string? outlookCalendarKey = null,
            bool allTime = false,
            bool toOutlook = false,
            string? outlookTargetKey = null)
        {
            AllTime = allTime;
            ToOutlook = toOutlook;
            OutlookTargetKey = string.IsNullOrWhiteSpace(outlookTargetKey) ? null : outlookTargetKey;
            OutlookCalendarKey = string.IsNullOrWhiteSpace(outlookCalendarKey) ? null : outlookCalendarKey;
            FromOutlook = fromOutlook;
            OutlookOwner = string.IsNullOrWhiteSpace(outlookOwner) ? null : outlookOwner!.Trim();
            OutlookCalendar = string.IsNullOrWhiteSpace(outlookCalendar) ? null : outlookCalendar!.Trim();
            PrivateEvents = Enum.IsDefined(typeof(PrivateEvents), privateEvents) ? privateEvents : PrivateEvents.HideDetails;
            AutoCopy = autoCopy;
            IntervalMinutes = Array.IndexOf(Intervals, intervalMinutes) >= 0 ? intervalMinutes : 30;
            // Дни со знаком: период, целиком лежащий в прошлом (DaysForward < 0) или в будущем (DaysBack < 0), сохраняется
            // как есть, а не сжимается до «сегодня». Начало не позже конца.
            DaysBack = Clamp(daysBack);
            DaysForward = Math.Max(Clamp(daysForward), -DaysBack);
        }

        /// <summary>Источник — Outlook этого компьютера (иначе — подключение «Источник по EWS»).</summary>
        public bool FromOutlook { get; }

        /// <summary>Записывать в другой календарь открытого Outlook вместо приёмника EWS.</summary>
        public bool ToOutlook { get; }

        /// <summary>Только точный идентификатор папки: приёмник нельзя подбирать по названию.</summary>
        public string? OutlookTargetKey { get; }

        /// <summary>Название календаря Outlook (как в списке) или имя владельца общего календаря.</summary>
        public string? OutlookCalendar { get; }

        /// <summary>
        /// Как был найден общий календарь (ФИО или адрес, введённые человеком), если его нет в панели Outlook: по этому
        /// имени он находится заново после перезапуска.
        /// </summary>
        public string? OutlookOwner { get; }

        /// <summary>Идентификатор папки календаря Outlook (EntryID) — по нему выбор узнаётся; подпись — запасной путь.</summary>
        public string? OutlookCalendarKey { get; }

        public PrivateEvents PrivateEvents { get; }

        public bool AutoCopy { get; }

        public int IntervalMinutes { get; }

        public int DaysBack { get; }

        public int DaysForward { get; }

        /// <summary>
        /// Период — «всё время»: все события календаря, прошлые и будущие, в пределах дат, которые принимает Exchange
        /// (<see cref="TargetTimeZone.MinPeriodDate"/> — <see cref="TargetTimeZone.MaxPeriodDate"/>). Дни назад и вперёд
        /// при этом сохраняются: выбор другого периода возвращается к ним.
        /// </summary>
        public bool AllTime { get; }

        /// <summary>Период автокопирования на дату <paramref name="today"/>: первый и последний день включительно.</summary>
        public (DateTime First, DateTime Last) Window(DateTime today) => AllTime
            ? (TargetTimeZone.MinPeriodDate, TargetTimeZone.MaxPeriodDate)
            : (today.Date.AddDays(-DaysBack), today.Date.AddDays(DaysForward));

        private static int Clamp(int days) => Math.Max(-MaxDays, Math.Min(MaxDays, days));
    }

    /// <summary>
    /// Файл <see cref="CopySettings"/>. Повреждённый или чужой файл не мешает работе: читаются значения по умолчанию
    /// (настройки копирования восстановимы — человек выберет их заново), запись — атомарная, как у профиля.
    /// </summary>
    public static class CopySettingsFile
    {
        private static readonly Encoding Utf8NoBom = new UTF8Encoding(false);

        public static CopySettings Load(string path)
        {
            TryLoad(path, out CopySettings settings);
            return settings;
        }

        /// <summary>
        /// Чтение с признаком, можно ли потом перезаписать файл. Файл есть, но не открылся (занят антивирусом при входе в
        /// Windows, нет прав) — после трёх попыток значения по умолчанию и <c>false</c>: записав их, программа стёрла бы
        /// настройки человека. Повреждённое содержимое — значения по умолчанию и <c>true</c>: в нём нечего беречь.
        /// </summary>
        public static bool TryLoad(string path, out CopySettings settings)
        {
            for (int attempt = 1; ; attempt++)
            {
                try
                {
                    settings = Read(path);
                    return true;
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                {
                    if (attempt >= 3)
                    {
                        settings = new CopySettings();
                        return false;
                    }

                    System.Threading.Thread.Sleep(200);
                }
            }
        }

        private static CopySettings Read(string path)
        {
            try
            {
                if (!File.Exists(path))
                {
                    return new CopySettings();
                }

                using (var stream = File.OpenRead(path))
                {
                    if (!(new DataContractJsonSerializer(typeof(Document)).ReadObject(stream) is Document d))
                    {
                        return new CopySettings();
                    }

                    return new CopySettings(
                        d.Source != "ews",
                        d.OutlookCalendar,
                        d.PrivateEvents == "all" ? PrivateEvents.CopyAll : d.PrivateEvents == "skip" ? PrivateEvents.Skip : PrivateEvents.HideDetails,
                        d.AutoCopy,
                        d.IntervalMinutes,
                        d.DaysBack ?? 30,
                        d.DaysForward ?? 92,
                        d.OutlookOwner,
                        d.OutlookCalendarKey,
                        d.AllTime,
                        d.Target == "outlook",
                        d.OutlookTargetKey);
                }
            }
            catch (Exception ex) when (ex is SerializationException || ex is XmlException || ex is ArgumentException || ex is NotSupportedException)
            {
                return new CopySettings();
            }
        }

        /// <exception cref="IOException">Нет места, файл занят.</exception>
        /// <exception cref="UnauthorizedAccessException">Нет прав на запись в папку настроек.</exception>
        public static void Save(string path, CopySettings settings)
        {
            if (settings is null)
            {
                throw new ArgumentNullException(nameof(settings));
            }

            var document = new Document
            {
                Source = settings.FromOutlook ? "outlook" : "ews",
                OutlookCalendar = settings.OutlookCalendar,
                PrivateEvents = settings.PrivateEvents == PrivateEvents.CopyAll ? "all" : settings.PrivateEvents == PrivateEvents.Skip ? "skip" : "hide",
                AutoCopy = settings.AutoCopy,
                IntervalMinutes = settings.IntervalMinutes,
                DaysBack = settings.DaysBack,
                DaysForward = settings.DaysForward,
                OutlookOwner = settings.OutlookOwner,
                OutlookCalendarKey = settings.OutlookCalendarKey,
                AllTime = settings.AllTime,
                Target = settings.ToOutlook ? "outlook" : "ews",
                OutlookTargetKey = settings.OutlookTargetKey,
            };

            string fullPath = Path.GetFullPath(path);
            string? directory = Path.GetDirectoryName(fullPath);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            string tempPath = fullPath + "." + Guid.NewGuid().ToString("N").Substring(0, 8) + ".tmp";
            try
            {
                using (var stream = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                using (XmlDictionaryWriter writer = JsonReaderWriterFactory.CreateJsonWriter(stream, Utf8NoBom, ownsStream: false, indent: true))
                {
                    new DataContractJsonSerializer(typeof(Document)).WriteObject(writer, document);
                    writer.Flush();
                    stream.Flush(flushToDisk: true);
                }

                FileSafety.ReplaceWith(tempPath, fullPath);
            }
            finally
            {
                FileSafety.DeleteQuietly(tempPath);
            }
        }

        [DataContract]
        private sealed class Document
        {
            [DataMember(Name = "source", Order = 1)]
            public string? Source { get; set; }

            [DataMember(Name = "outlookCalendar", Order = 2)]
            public string? OutlookCalendar { get; set; }

            [DataMember(Name = "privateEvents", Order = 3)]
            public string? PrivateEvents { get; set; }

            [DataMember(Name = "autoCopy", Order = 4)]
            public bool AutoCopy { get; set; }

            [DataMember(Name = "intervalMinutes", Order = 5)]
            public int IntervalMinutes { get; set; }

            [DataMember(Name = "daysBack", Order = 6)]
            public int? DaysBack { get; set; }

            [DataMember(Name = "daysForward", Order = 7)]
            public int? DaysForward { get; set; }

            [DataMember(Name = "outlookOwner", Order = 8)]
            public string? OutlookOwner { get; set; }

            [DataMember(Name = "outlookCalendarId", Order = 9)]
            public string? OutlookCalendarKey { get; set; }

            [DataMember(Name = "allTime", Order = 10)]
            public bool AllTime { get; set; }

            [DataMember(Name = "target", Order = 11)]
            public string? Target { get; set; }

            [DataMember(Name = "outlookTargetId", Order = 12, EmitDefaultValue = false)]
            public string? OutlookTargetKey { get; set; }
        }
    }
}
