using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using IwoBridge.Core.Sync;
using IwoBridge.InMemory;
using IwoBridge.Outlook;

namespace IwoBridge.Wpf.Services
{
    /// <summary>Календарь на выбор в списке «Outlook на этом компьютере».</summary>
    public sealed class SourceChoice
    {
        /// <param name="isCurrent">Этот календарь сейчас открыт в окне Outlook — выбирается по умолчанию.</param>
        /// <param name="key">Постоянный идентификатор (EntryID папки) — по нему выбор узнаётся после перезапуска; <c>null</c> — подпись.</param>
        public SourceChoice(string label, ISourceCalendar calendar, bool isCurrent = false, string? key = null,
            Func<ISourceCalendar, ICopyDestination>? openDestination = null)
        {
            Label = label ?? throw new ArgumentNullException(nameof(label));
            Calendar = calendar ?? throw new ArgumentNullException(nameof(calendar));
            IsCurrent = isCurrent;
            Key = string.IsNullOrEmpty(key) ? label : key!;
            OpenDestination = openDestination;
        }

        internal Func<ISourceCalendar, ICopyDestination>? OpenDestination { get; }

        /// <summary>
        /// Чем календарь узнаётся при следующем чтении списка: подпись зависит от того, есть ли у Outlook окно (группы
        /// панели), а идентификатор папки — нет.
        /// </summary>
        public string Key { get; }

        public string Label { get; }

        public ISourceCalendar Calendar { get; }

        public bool IsCurrent { get; }
    }

    /// <summary>
    /// Календари Outlook этого компьютера — за портом, чтобы модель окна не зависела от COM и проверялась тестами.
    /// </summary>
    public interface IOutlookCalendars
    {
        /// <summary>Установлен ли Outlook (иначе вариант «Outlook» в окне недоступен).</summary>
        bool IsAvailable { get; }

        /// <summary>
        /// Календари открытого Outlook, в том числе «Общие календари»; открытый сейчас помечен. Outlook не открыт —
        /// исключение с понятным текстом.
        /// </summary>
        Task<IReadOnlyList<SourceChoice>> ListAsync();

        /// <summary>Общий календарь по имени владельца (адресная книга Outlook). Не найден — исключение с понятным текстом.</summary>
        Task<SourceChoice> FindSharedAsync(string owner);
    }

    /// <summary>Настоящий Outlook через адаптер <see cref="OutlookSession"/>.</summary>
    public sealed class OutlookCalendars : IOutlookCalendars, IDisposable
    {
        private readonly OutlookSession _session = new OutlookSession();

        public bool IsAvailable => OutlookSession.IsInstalled;

        public async Task<IReadOnlyList<SourceChoice>> ListAsync()
        {
            IReadOnlyList<OutlookCalendarRef> calendars = await _session.ListCalendarsAsync().ConfigureAwait(true);
            return calendars.Select(Choice).ToArray();
        }

        public async Task<SourceChoice> FindSharedAsync(string owner)
        {
            OutlookCalendarRef calendar = await _session.FindSharedAsync(owner).ConfigureAwait(true);
            return Choice(calendar);
        }

        private SourceChoice Choice(OutlookCalendarRef calendar) => new SourceChoice(
            calendar.Label, _session.Open(calendar), calendar.IsCurrent, calendar.EntryId,
            source => new OutlookCopyDestination(calendar.Label, _session.OpenTarget(calendar, source)));

        public void Dispose()
        {
            _session.Dispose();
        }
    }

    /// <summary>
    /// Выдуманные исходные календари демонстрационного режима: рабочий (встречи, серия, личное событие, вложение) и
    /// пустой. Тот же экран копирования без Outlook и сервера.
    /// </summary>
    public sealed class DemoSources : IOutlookCalendars
    {
        private static readonly AttachmentContent DemoFile = new AttachmentContent(
            "материалы.txt", System.Text.Encoding.UTF8.GetBytes("Демонстрационные материалы к встрече."));

        /// <summary>Выдуманный рабочий календарь — общий для списка «Outlook» и источника «по EWS» демонстрации.</summary>
        public static readonly InMemorySource Work = CreateWork(DateTime.Today);

        private static InMemorySource CreateWork(DateTime today)
        {
            SourceItem[] items = Seed(today).ToArray();
            var work = new InMemorySource("Петрова Анна Сергеевна — Общие календари (демонстрация)", items)
            {
                CategoryColors = new Dictionary<string, CategoryColor>
                {
                    ["Красная категория"] = CategoryColor.Red,
                    ["Бюджет"] = CategoryColor.DarkGreen,
                    ["Подрядчики"] = CategoryColor.Orange,
                    ["Обучение"] = CategoryColor.Purple,
                },
            };
            work.Put(items.Single(item => item.SourceId == "DEMO-FILE"), new[] { DemoFile });
            return work;
        }

        private readonly ICopyTarget _demoOutlookTarget = new InMemoryCopyTarget();

        public bool IsAvailable => true;

        public Task<IReadOnlyList<SourceChoice>> ListAsync()
        {
            IReadOnlyList<SourceChoice> list = new[]
            {
                new SourceChoice(Work.Label, Work, isCurrent: true),
                new SourceChoice("Отпуска — demo@example.test (демонстрация)", new InMemorySource("Отпуска (демонстрация)", Array.Empty<SourceItem>()),
                    openDestination: _ => new OutlookCopyDestination("Отпуска — demo@example.test (демонстрация)", _demoOutlookTarget)),
            };
            return Task.FromResult(list);
        }

        /// <summary>Любое имя «находится» — пустым выдуманным общим календарём.</summary>
        public Task<SourceChoice> FindSharedAsync(string owner)
        {
            string label = owner.Trim() + " — общий календарь (демонстрация)";
            return Task.FromResult(new SourceChoice(label, new InMemorySource(label, Array.Empty<SourceItem>())));
        }

        private static IEnumerable<SourceItem> Seed(DateTime today)
        {
            DateTime At(int day, int hour) => DateTime.SpecifyKind(today.AddDays(day).AddHours(hour - 3), DateTimeKind.Utc);
            string[] subjects = { "Планёрка отдела", "Совещание по бюджету", "Встреча с подрядчиком", "Разбор заявок", "Обучение", "Отчёт за неделю" };
            string[]?[] categories = { null, new[] { "Бюджет" }, new[] { "Подрядчики" }, null, new[] { "Обучение" }, new[] { "Красная категория" } };
            for (int i = 0; i < 36; i++)
            {
                int day = -14 + i;
                yield return new SourceItem(
                    "DEMO-" + i.ToString("D3", System.Globalization.CultureInfo.InvariantCulture),
                    subjects[i % subjects.Length] + (i >= subjects.Length ? " (" + (i / subjects.Length + 1) + ")" : string.Empty),
                    "Переговорная " + (i % 3 + 1),
                    "Повестка: пункты 1–3.",
                    At(day, 9 + i % 6),
                    At(day, 10 + i % 6),
                    categories: categories[i % categories.Length]);
            }

            yield return new SourceItem(
                "DEMO-SERIES", "Еженедельная сводка", "Зал 2", null, At(-7, 11), At(-7, 12),
                recurrence: new RecurrenceRule(RecurrencePattern.Weekly, 1, today.AddDays(-7), days: (WeekDays)(1 << (int)today.AddDays(-7).DayOfWeek)),
                categories: new[] { "Отчётность" });
            yield return new SourceItem(
                "DEMO-PRIVATE", "Врач", "Поликлиника", "Анализы", At(2, 15), At(2, 16), sensitivity: ItemSensitivity.Private);
            yield return new SourceItem(
                "DEMO-FILE", "Защита проекта", "Зал 1", "Материалы во вложении.", At(5, 14), At(5, 15),
                attachments: new[] { new SyncAttachment(DemoFile.Name, DemoFile.Content.LongLength) });
            yield return new SourceItem("DEMO-ALLDAY", "Выездной день", null, null, At(9, 3), At(10, 3), isAllDay: true, busy: FreeBusy.OutOfOffice);
        }
    }
}
