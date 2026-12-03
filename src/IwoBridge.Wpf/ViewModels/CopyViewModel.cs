using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using IwoBridge.App.Configuration;
using IwoBridge.App.Copy;
using IwoBridge.App.History;
using IwoBridge.Core.Sync;
using IwoBridge.Core.Time;
using IwoBridge.Wpf.Messages;
using IwoBridge.Wpf.Mvvm;
using IwoBridge.Wpf.Services;
using IwoBridge.Wpf.Text;

namespace IwoBridge.Wpf.ViewModels
{
    /// <summary>
    /// Экран копирования «откуда → куда»: приёмник EWS или другой календарь открытого Outlook.
    /// Предпросмотр показывает каждое действие (создать, перезаписать, удалить копию) с флажком —
    /// человек выбирает, что выполнить. Затем подтверждение, ход работы с остановкой и итог со сбоями по событиям.
    ///
    /// Правила, которые держит модель:
    ///  - выполнить можно только предпросмотр, построенный для текущих источника, приёмника и периода — их смена
    ///    сбрасывает его; после выполнения он израсходован;
    ///  - трогаются только копии моста; события приёмника без метки не видны и не меняются (ядро);
    ///  - массовое удаление копий — только после явной отметки «подтверждаю» и нового предпросмотра.
    /// </summary>
    public sealed partial class CopyViewModel : ObservableObject
    {
        private readonly IDialogService _dialogs;
        private readonly IOutlookCalendars? _outlook;
        private readonly Func<DateTime> _today;
        private readonly IOperationLog? _log;

        private ITargetSession? _target;
        private ITargetSession? _ewsSource;
        private SourceKind _sourceKind;
        private IReadOnlyList<SourceChoice> _outlookCalendars = Array.Empty<SourceChoice>();
        private SourceChoice? _outlookCalendar;
        private string? _outlookError;
        private string? _outlookLogged;
        private bool _isLoadingOutlook;
        private string _calendarSearch = string.Empty;
        private readonly List<SourceChoice> _foundShared = new List<SourceChoice>();
        private readonly ICopySettingsStore? _settingsStore;
        private string? _savedCalendar;
        private string? _savedCalendarKey;
        private int _daysBack;
        private int _daysForward;
        private readonly Func<bool> _otherBusy;
        private string? _savedOwner;
        private string? _ownerOfFound;
        private PrivacyOption _privacy;

        private DateTime? _periodStart;
        private DateTime? _periodEnd;
        private bool _allTime;
        private bool _allowMassDelete;
        private string? _validationError;
        private CopyPreview? _preview;
        private CopyRunner? _runner;
        private IReadOnlyList<CopyRow> _rows = Array.Empty<CopyRow>();
        private bool _isBusy;
        private bool _isWriting;
        private bool _isStopping;
        private string _progressText = string.Empty;
        private int _progressValue;
        private int _progressMaximum;
        private string? _resultTitle;
        private string? _resultText;
        private bool _resultIsSuccess;
        private UserMessage? _error;
        private CancellationTokenSource? _cancellation;

        /// <param name="settings">Настройки копирования между запусками; <c>null</c> — не запоминаются.</param>
        /// <param name="timer">Таймер автокопирования; <c>null</c> — автокопирование не срабатывает (тесты экрана).</param>
        /// <param name="autostart">Автозапуск с Windows; <c>null</c> — недоступен (демонстрационный режим).</param>
        public CopyViewModel(
            IDialogService dialogs,
            IOutlookCalendars? outlook,
            Func<DateTime>? today = null,
            ICopySettingsStore? settings = null,
            IOneShotTimer? timer = null,
            IAutostart? autostart = null,
            Func<bool>? otherBusy = null,
            IOperationLog? log = null)
        {
            _dialogs = dialogs ?? throw new ArgumentNullException(nameof(dialogs));
            _outlook = outlook;
            _log = log;
            // «Сегодня» — в поясе календаря приёмника: от него считаются границы периода, и около полуночи дата
            // компьютера в другом поясе сдвинула бы скользящий период на день.
            _today = today ?? (() => UseOutlookTarget || _target is null
                ? DateTime.Today
                : _target.TimeZone.UtcToLocal(DateTime.UtcNow).Date);
            _settingsStore = settings;
            _otherBusy = otherBusy ?? (() => false);

            // Сохранённое: источник, календарь Outlook, правило личных, период (скользящий — дни назад и вперёд от сегодня).
            // По умолчанию — от месяца назад до трёх месяцев вперёд: недавнее и ближайшее, что видно в календаре.
            CopySettings saved = settings?.Load() ?? new CopySettings();
            _useOutlookTarget = saved.ToOutlook;
            _savedOutlookTargetKey = saved.OutlookTargetKey;
            _sourceKind = _useOutlookTarget || (OutlookAvailable && saved.FromOutlook) ? SourceKind.Outlook : SourceKind.Ews;
            _savedCalendar = saved.OutlookCalendar;
            _savedCalendarKey = saved.OutlookCalendarKey;
            _savedOwner = saved.OutlookOwner;
            _daysBack = saved.DaysBack;
            _daysForward = saved.DaysForward;
            _allTime = saved.AllTime;
            (DateTime first, DateTime last) = saved.Window(_today());
            _periodStart = first;
            _periodEnd = last;
            PrivacyOptions = new[]
            {
                new PrivacyOption(PrivateEvents.HideDetails, "только «занято»"),
                new PrivacyOption(PrivateEvents.CopyAll, "копировать полностью"),
                new PrivacyOption(PrivateEvents.Skip, "не копировать"),
            };
            _privacy = PrivacyOptions.First(o => o.Value == saved.PrivateEvents);

            RefreshOutlookCommand = new AsyncCommand(() => RefreshOutlookAsync(substitute: true), () => OutlookAvailable && !_isBusy && !_isLoadingOutlook);
            FindOutlookCalendarCommand = new AsyncCommand(
                FindOutlookCalendarAsync, () => OutlookAvailable && !_isBusy && !_isLoadingOutlook && _calendarSearch.Trim().Length > 0);
            PreviewCommand = new AsyncCommand(PreviewAsync, () => CanPreview);
            CopyCommand = new AsyncCommand(CopyAsync, () => CanCopy);
            StopCommand = new RelayCommand(Stop, () => _isBusy && !_isStopping);
            SelectAllCommand = new RelayCommand(() => Select(true), () => HasPreview && !_isBusy);
            SelectNoneCommand = new RelayCommand(() => Select(false), () => HasPreview && !_isBusy);
            SetRecentCommand = new RelayCommand(() => SetPeriod(_today().AddMonths(-1), _today().AddMonths(3)), () => !_isBusy);
            SetThisYearCommand = new RelayCommand(() => SetPeriod(new DateTime(_today().Year, 1, 1), new DateTime(_today().Year, 12, 31)), () => !_isBusy);
            SetAllTimeCommand = new RelayCommand(() => IsAllTime = true, () => !_isBusy && !_allTime);
            ChooseDatesCommand = new RelayCommand(() => IsAllTime = false, () => !_isBusy && _allTime);
            bool enableAuto = saved.AutoCopy && (!UseOutlookTarget || CanStartHiddenWithOutlook);
            Auto = new AutoCopyViewModel(timer ?? new InertTimer(), autostart, RunScheduledAsync, SaveSettings, enableAuto, saved.IntervalMinutes);
        }

        /// <summary>Автокопирование «раз в N» — расписание; запуск — <see cref="RunScheduledAsync"/>.</summary>
        public AutoCopyViewModel Auto { get; }

        /// <summary>Варианты для личных (Private) событий источника.</summary>
        public IReadOnlyList<PrivacyOption> PrivacyOptions { get; }

        public PrivacyOption Privacy
        {
            get => _privacy;
            set
            {
                if (value != null && !_isBusy && SetProperty(ref _privacy, value))
                {
                    Invalidate();
                    SaveSettings();
                }
            }
        }

        /// <summary>
        /// Один автоматический запуск: за скользящий период (те же дни назад и вперёд, что выбраны сейчас, — от текущей
        /// даты) выполняются рекомендованные действия плана (<see cref="CopyPreview.Recommended"/>) — без вопросов.
        /// Открытый предпросмотр закрывается: после записи он устарел бы, и его выполнение создало бы дубли.
        /// Идёт другая операция — пропуск (расписание повторит через минуту).
        /// </summary>
        public async Task<AutoRunOutcome> RunScheduledAsync()
        {
            // Одна операция за раз на всё окно: идёт копирование, очистка или открыт вопрос («Скопировать?», «Подключение»,
            // подтверждение удаления) — ждать; иначе календарь изменился бы под открытым вопросом.
            if (_isBusy || _isLoadingOutlook || _otherBusy() || _dialogs.IsShowingDialog)
            {
                return new AutoRunOutcome("пропущено: идёт другая операция", isProblem: false, skipped: true);
            }

            // Запуск не выполнен по причине (нет приёмника, календаря, источника) — тоже в журнал: видно, почему не копировалось.
            AutoRunOutcome NotRun(AutoRunOutcome outcome) =>
                RecordAuto(outcome, DateTime.UtcNow, SelectedSource?.Label, TargetLabel, string.Empty, null, false);

            if (UseEwsTarget && _target is null)
            {
                return NotRun(new AutoRunOutcome("приёмник не настроен", isProblem: true));
            }

            if (_sourceKind == SourceKind.Outlook)
            {
                int scheduleRevision = Auto.ScheduleRevision;
                bool viaOutlook = UseOutlookTarget;
                ITargetSession? ewsTarget = _target;
                // Список — заново перед каждым запуском: Outlook мог открыться позже программы (запуск с Windows) или
                // быть перезапущен. Выбранный календарь не подменяется другим: не нашёлся — запуск не выполняется.
                await RefreshOutlookAsync(substitute: false).ConfigureAwait(true);

                // Не применяем результат отложенного запуска после отмены расписания или смены маршрута.
                if (Auto.ScheduleRevision != scheduleRevision || _sourceKind != SourceKind.Outlook || UseOutlookTarget != viaOutlook
                    || (!viaOutlook && !ReferenceEquals(ewsTarget, _target)))
                {
                    return new AutoRunOutcome("пропущено: изменилось расписание или направление", isProblem: false, skipped: true);
                }

                if (_isBusy || _otherBusy() || _dialogs.IsShowingDialog)
                {
                    return new AutoRunOutcome("пропущено: идёт другая операция", isProblem: false, skipped: true);
                }

                if (_outlookCalendar is null)
                {
                    string name = _savedCalendar ?? _savedOwner ?? "выбранный";
                    return NotRun(new AutoRunOutcome(
                        OutlookError ?? ("календарь «" + name + "» не найден в Outlook — откройте его в Outlook"), isProblem: true));
                }
            }

            ISourceCalendar? source = SelectedSource;
            if (source is null)
            {
                return NotRun(new AutoRunOutcome("источник по EWS не настроен", isProblem: true));
            }

            string? sameMailbox = SameMailboxError();
            if (sameMailbox != null)
            {
                return NotRun(new AutoRunOutcome(sameMailbox, isProblem: true, needsAttention: true));
            }

            ICopyDestination? target = OpenDestination();
            if (target is null)
            {
                return NotRun(new AutoRunOutcome(UseOutlookTarget
                    ? "выбранный календарь-приёмник не найден в Outlook" : "приёмник не настроен", isProblem: true));
            }

            // Скользящий период: те же дни назад и вперёд — от сегодняшней даты; поля периода на экране сдвигаются тоже.
            CopySettings settings = CurrentSettings();
            (DateTime first, DateTime last) = settings.Window(_today());
            ShowPeriod(first, last);
            (DateTime startUtc, DateTime endUtc) = target.TimeZone.PeriodFromLocalDates(first, last);
            ClearPreview();
            ClearResult();
            Begin("Автокопирование: читаю календари…");
            Task<AutoRunOutcome> work = AutoCoreAsync(target, source, settings, startUtc, endUtc, OperationHistory.Period(first, last));
            Operation = work;
            return await work.ConfigureAwait(true);
        }

        private async Task<AutoRunOutcome> AutoCoreAsync(
            ICopyDestination target, ISourceCalendar source, CopySettings settings, DateTime startUtc, DateTime endUtc, string period)
        {
            DateTime started = DateTime.UtcNow;
            string stamp = DateTime.Now.ToString("HH:mm", RussianText.Culture);
            _log?.Info("Автокопирование начато: " + source.Label + " → " + target.TargetLabel + " [" + period + "]");
            CopyResult? result = null;
            AutoRunOutcome outcome;
            bool cancelled = false;
            try
            {
                var runner = new CopyRunner(source, target.CopyTarget, target.StopsBatch, settings.PrivateEvents, target.NeedsAttention);
                (CopyPreview preview, CopyResult done) = await runner.SyncAsync(startUtc, endUtc, NewProgress(), _cancellation!.Token).ConfigureAwait(true);
                result = done;
                string? incompleteSource = preview.Plan.DeletesSuppressedReason;
                ShowResult(done, target, incompleteSource);
                ResultTitle = "Автокопирование в " + stamp + ": " + (ResultTitle ?? string.Empty).ToLower(RussianText.Culture);
                outcome = AutoOutcome(done, target, incompleteSource);
                cancelled = done.Cancelled;
            }
            catch (OperationCanceledException)
            {
                outcome = new AutoRunOutcome("остановлено", isProblem: false, cancelled: true);
                cancelled = true;
            }
#pragma warning disable CA1031 // Ошибка показывается и попадает в уведомление; расписание продолжается.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                Error = DescribeError(ex, target);
                outcome = ConnectionOutcome(target, ex, Error.Title);
            }
            finally
            {
                End();
            }

            return RecordAuto(outcome, started, source.Label, target.TargetLabel, period, result, cancelled, OperationHistory.Details(ResultText, Error));
        }

        private static AutoRunOutcome AutoOutcome(CopyResult result, ICopyDestination target, string? incompleteSource)
        {
            if (result.RefusedReason != null)
            {
                return new AutoRunOutcome("не выполнено — " + result.RefusedReason + " Откройте программу и проверьте план вручную.", isProblem: true);
            }

            bool waitForServerRecovery = result.Failures.Any(f => target.IsInternalServerError(f.Exception));
            if (result.Fatal != null)
            {
                return ConnectionOutcome(target, result.Fatal, target.Describe(result.Fatal).Title, waitForServerRecovery);
            }

            if (result.Cancelled && result.Failures.Count == 0)
            {
                return new AutoRunOutcome("остановлено", isProblem: false, cancelled: true);
            }

            string done = result.Done == 0 && result.Failures.Count == 0
                ? incompleteSource == null ? "изменений нет" : "нет подтверждённых изменений"
                : CopyTexts.DescribeDone(result).TrimEnd('.').ToLower(RussianText.Culture);
            if (result.Failures.Count > 0)
            {
                done += ", не удалось: " + RussianText.Number(result.Failures.Count);
            }

            if (incompleteSource != null)
            {
                done += ", источник прочитан не полностью";
            }

            return new AutoRunOutcome(done, isProblem: result.Failures.Count > 0 || incompleteSource != null,
                waitForServerRecovery: waitForServerRecovery || incompleteSource != null);
        }

        private static AutoRunOutcome ConnectionOutcome(ICopyDestination target, Exception error, string summary, bool waitForRecovery = false) =>
            new AutoRunOutcome(summary, isProblem: true, needsAttention: target.NeedsAttention(error),
                waitForServerRecovery: waitForRecovery || target.IsInternalServerError(error));

        /// <summary>
        /// Автозапуск — в журнал (и в консоль): каждый выполненный или не выполненный по причине запуск, кроме пропуска
        /// «идёт другая операция» — он повторится через минуту и ничего не сообщает.
        /// </summary>
        private AutoRunOutcome RecordAuto(
            AutoRunOutcome outcome, DateTime startedUtc, string? source, string target, string period, CopyResult? result, bool cancelled,
            IEnumerable<string>? details = null)
        {
            if (!outcome.Skipped)
            {
                OperationHistory.Write(_log, () => new OperationRecord(
                    OperationKind.AutoCopy,
                    startedUtc,
                    DateTime.UtcNow,
                    cancelled ? OperationOutcome.Cancelled : outcome.IsProblem ? OperationOutcome.Problem : OperationOutcome.Success,
                    source,
                    target,
                    period,
                    result?.Created ?? 0,
                    result?.Updated ?? 0,
                    result?.Deleted ?? 0,
                    result?.Failures.Count ?? 0,
                    outcome.Summary,
                    details));
            }

            return outcome;
        }

        /// <summary>Текущие настройки копирования (для сохранения и автокопирования).</summary>
        /// <remarks>
        /// Период хранится как дни назад и вперёд от даты, когда человек его выбрал (<see cref="_daysBack"/>), — а не
        /// пересчитывается из полей дат: иначе «скользящий» период стоял бы на датах дня запуска программы.
        /// </remarks>
        internal CopySettings CurrentSettings()
        {
            return new CopySettings(
                _sourceKind == SourceKind.Outlook,
                _outlookCalendar?.Label ?? _savedCalendar,
                _privacy.Value,
                Auto?.IsEnabled ?? false,
                Auto?.IntervalMinutes ?? 30,
                _daysBack,
                _daysForward,
                _foundShared.Any(f => f.Key == _outlookCalendar?.Key) ? _ownerOfFound : _savedOwner,
                _outlookCalendar?.Key ?? _savedCalendarKey,
                _allTime,
                UseOutlookTarget,
                _savedOutlookTargetKey);
        }

        private string? SameMailboxError()
        {
            if (UseOutlookTarget)
            {
                return _outlookCalendar != null && _outlookTarget != null
                    && string.Equals(_outlookCalendar.Key, _outlookTarget.Key, StringComparison.OrdinalIgnoreCase)
                    ? "источник и приёмник — один и тот же календарь Outlook" : null;
            }

            return _sourceKind == SourceKind.Ews && _ewsSource != null && _target != null && !_target.IsDemo
                && string.Equals(_ewsSource.TargetLabel, _target.TargetLabel, StringComparison.OrdinalIgnoreCase)
                ? "источник по EWS и приёмник — один и тот же ящик" : null;
        }

        /// <summary>Показать период на экране, не меняя запомненных дней (автокопирование сдвигает его каждый день).</summary>
        private void ShowPeriod(DateTime first, DateTime last)
        {
            _periodStart = first;
            _periodEnd = last;
            OnPropertyChanged(nameof(PeriodStart));
            OnPropertyChanged(nameof(PeriodEnd));
        }

        private void SaveSettings()
        {
            // Пока модель строится (Auto ещё нет), сохранять нечего: значения только что прочитаны.
            if (_settingsStore is null || Auto is null)
            {
                return;
            }

            try
            {
                _settingsStore.Save(CurrentSettings());
            }
            catch (Exception ex) when (ex is System.IO.IOException || ex is UnauthorizedAccessException)
            {
                // Папка программы только для чтения — настройки не запомнятся, работа продолжается.
                System.Diagnostics.Trace.TraceWarning("Настройки копирования не сохранены: " + ex.Message);
            }
        }

        /// <summary>Таймер, который никогда не срабатывает (модель без расписания — тесты экрана).</summary>
        private sealed class InertTimer : IOneShotTimer
        {
            public event EventHandler? Elapsed
            {
                add { }
                remove { }
            }

            public void Schedule(TimeSpan due)
            {
            }

            public void Cancel()
            {
            }

            public void Dispose()
            {
            }
        }

        public AsyncCommand RefreshOutlookCommand { get; }

        /// <summary>Найти календарь Outlook по <see cref="CalendarSearch"/>.</summary>
        public AsyncCommand FindOutlookCalendarCommand { get; }

        public AsyncCommand PreviewCommand { get; }

        public AsyncCommand CopyCommand { get; }

        public RelayCommand StopCommand { get; }

        public RelayCommand SelectAllCommand { get; }

        public RelayCommand SelectNoneCommand { get; }

        public RelayCommand SetRecentCommand { get; }

        public RelayCommand SetThisYearCommand { get; }

        /// <summary>Период — «всё время» (<see cref="IsAllTime"/>).</summary>
        public RelayCommand SetAllTimeCommand { get; }

        /// <summary>Вернуться от «всего времени» к датам (прежние дни назад и вперёд от сегодня).</summary>
        public RelayCommand ChooseDatesCommand { get; }

        // ---- Приёмник и источник ----

        public bool HasTarget => UseOutlookTarget ? _outlookTarget != null : _target != null;

        public string TargetLabel => UseOutlookTarget
            ? _outlookTarget is null ? "Выберите календарь Outlook" : "Outlook: " + _outlookTarget.Label
            : _target?.TargetLabel ?? "Приёмник не настроен";

        public string EwsTargetLabel => _target?.TargetLabel ?? "не настроен";

        public string TimeZoneText => UseOutlookTarget ? "Windows (Outlook)"
            : _target is null ? string.Empty : RussianText.Zone(_target.TimeZone);

        /// <summary>Новый приёмник (или его нет): предпросмотр прежнего сбрасывается. Во время операции не меняется.</summary>
        public void SetTarget(ITargetSession? target)
        {
            ThrowIfBusy();
            _target = target;
            OnPropertyChanged(nameof(HasEwsTarget));
            OnPropertyChanged(nameof(EwsTargetLabel));
            if (UseEwsTarget)
            {
                if (target != null)
                {
                    Auto.Resume();
                }

                DestinationChanged();
            }
        }

        /// <summary>Подключение «Источник по EWS» (или его нет).</summary>
        public void SetEwsSource(ITargetSession? source)
        {
            ThrowIfBusy();
            _ewsSource = source;
            if (source != null)
            {
                Auto?.Resume();
            }
            if (_sourceKind == SourceKind.Ews)
            {
                Invalidate();
            }

            OnPropertyChanged(nameof(HasEwsSource));
            OnPropertyChanged(nameof(EwsSourceLabel));
            Refresh();
        }


        public bool HasEwsSource => _ewsSource != null;

        public string EwsSourceLabel => _ewsSource?.TargetLabel ?? "не настроен";

        // ---- Период ----

        /// <summary>
        /// Период — «всё время»: все события календаря, прошлые и будущие, в пределах дат, которые принимает Exchange. Поля
        /// дат тогда скрыты, а дни назад и вперёд остаются прежними: выбор дат или другого периода возвращает к ним.
        /// </summary>
        public bool IsAllTime
        {
            get => _allTime;
            set
            {
                if (!_isBusy && value != _allTime)
                {
                    SwitchAllTime(value);
                }
            }
        }

        public DateTime? PeriodStart
        {
            get => _periodStart;
            set
            {
                if (value?.Date != _periodStart)
                {
                    LeaveAllTime(); // дата, выбранная человеком, — уже не «всё время»
                }

                if (SetProperty(ref _periodStart, value?.Date))
                {
                    if (value.HasValue)
                    {
                        _daysBack = Days(value.Value.Date, _today().Date);
                    }

                    Invalidate();
                    SaveSettings();
                }
            }
        }

        public DateTime? PeriodEnd
        {
            get => _periodEnd;
            set
            {
                if (value?.Date != _periodEnd)
                {
                    LeaveAllTime();
                }

                if (SetProperty(ref _periodEnd, value?.Date))
                {
                    if (value.HasValue)
                    {
                        _daysForward = Days(_today().Date, value.Value.Date);
                    }

                    Invalidate();
                    SaveSettings();
                }
            }
        }

        /// <summary>
        /// Дней от <paramref name="from"/> до <paramref name="to"/> со знаком, в пределах настроек: период в прошлом или
        /// будущем запоминается своим положением относительно сегодня, а не сжимается до сегодняшнего дня.
        /// </summary>
        private static int Days(DateTime from, DateTime to) => (int)Math.Max(-CopySettings.MaxDays, Math.Min(CopySettings.MaxDays, (to - from).TotalDays));

        public string? ValidationError
        {
            get => _validationError;
            private set => SetProperty(ref _validationError, value);
        }

        // ---- Предпросмотр ----

        public bool HasPreview => _preview != null;

        public IReadOnlyList<CopyRow> Rows
        {
            get => _rows;
            private set
            {
                if (SetProperty(ref _rows, value))
                {
                    OnPropertyChanged(nameof(RowCount));
                }
            }
        }

        public int RowCount => _rows.Count;

        public int UnchangedCount => _preview?.Plan.UnchangedCount ?? 0;

        /// <summary>Одной строкой: сколько создастся, перезапишется, удалится и сколько уже совпадает.</summary>
        public string Summary => _preview is null ? string.Empty
            : CopyTexts.Describe(_preview.Plan) + (_preview.MatchingOwn.Count == 0 ? string.Empty
                : ", уже есть у вас " + RussianText.Number(_preview.MatchingOwn.Count) + " (не отмечены)");

        public bool NothingToDo => _preview != null && _preview.Plan.IsEmpty;

        /// <summary>Подозрение на массовое удаление — почему план не выполняется без подтверждения.</summary>
        public string? BlockReason => _preview?.Plan.BlockReason;

        public bool IsBlocked => BlockReason != null;

        /// <summary>Источник прочитан не полностью — удаления в план не включены.</summary>
        public string? SuppressedReason => _preview?.Plan.DeletesSuppressedReason;

        /// <summary>Замечания чтения источника (что не попадёт в копию и почему); <c>null</c> — замечаний нет.</summary>
        public string? WarningsText => _preview is null || _preview.Warnings.Count == 0
            ? null
            : string.Join("\n", _preview.Warnings.Take(10).Select(w => "• " + w))
              + (_preview.Warnings.Count > 10 ? "\n• …и ещё " + RussianText.Number(_preview.Warnings.Count - 10) : string.Empty);

        /// <summary>Категории, которые получат копии, с образцом цвета в источнике (<see cref="CopyPreview.Categories"/>).</summary>
        public IReadOnlyList<CategoryRow> Categories { get; private set; } = Array.Empty<CategoryRow>();

        public bool HasCategories => _preview != null && _preview.Categories.Count > 0;

        /// <summary>Заголовок подсказки о категориях: сколько их и откуда у копии цвет.</summary>
        public string CategoriesHeader => _preview is null ? string.Empty : CopyTexts.CategoriesHeader(_preview.Categories.Count);

        public string? ConflictText => _preview is null || _preview.Plan.ConflictingSourceIds.Count == 0
            ? null
            : "Событий источника с одинаковым идентификатором: " + RussianText.Number(_preview.Plan.ConflictingSourceIds.Count)
              + " — они пропущены: неясно, какое из них копировать.";

        /// <summary>Пользователь подтвердил массовое удаление копий (действует со следующего предпросмотра).</summary>
        public bool AllowMassDelete
        {
            get => _allowMassDelete;
            set
            {
                if (SetProperty(ref _allowMassDelete, value))
                {
                    Invalidate();
                }
            }
        }

        // ---- Ход работы и итог ----

        public bool IsBusy
        {
            get => _isBusy;
            private set
            {
                if (SetProperty(ref _isBusy, value))
                {
                    OnPropertyChanged(nameof(IsIdle));
                    Refresh();
                }
            }
        }

        public bool IsIdle => !_isBusy;

        public string ProgressText
        {
            get => _progressText;
            private set => SetProperty(ref _progressText, value);
        }

        public int ProgressValue
        {
            get => _progressValue;
            private set => SetProperty(ref _progressValue, value);
        }

        public int ProgressMaximum
        {
            get => _progressMaximum;
            private set
            {
                if (SetProperty(ref _progressMaximum, value))
                {
                    OnPropertyChanged(nameof(IsProgressIndeterminate));
                }
            }
        }

        public bool IsProgressIndeterminate => _progressMaximum == 0;

        public string? ResultTitle
        {
            get => _resultTitle;
            private set
            {
                if (SetProperty(ref _resultTitle, value))
                {
                    OnPropertyChanged(nameof(HasResult));
                }
            }
        }

        public string? ResultText
        {
            get => _resultText;
            private set => SetProperty(ref _resultText, value);
        }

        public bool ResultIsSuccess
        {
            get => _resultIsSuccess;
            private set => SetProperty(ref _resultIsSuccess, value);
        }

        public bool HasResult => _resultTitle != null;

        public UserMessage? Error
        {
            get => _error;
            private set
            {
                if (SetProperty(ref _error, value))
                {
                    OnPropertyChanged(nameof(HasError));
                }
            }
        }

        public bool HasError => _error != null;

        /// <summary>Текущая операция — окно ждёт её при закрытии после «Остановить».</summary>
        public Task Operation { get; private set; } = Task.CompletedTask;

        public void Stop()
        {
            if (!_isBusy || _isStopping)
            {
                return;
            }

            _isStopping = true;
            ProgressText = _isWriting ? "Останавливаю после текущего события…" : "Останавливаю…";
            _cancellation?.Cancel();
            StopCommand.RaiseCanExecuteChanged();
        }

        private ISourceCalendar? SelectedSource => _sourceKind == SourceKind.Outlook ? _outlookCalendar?.Calendar : _ewsSource?.Source;

        // Пока Outlook отдаёт список календарей, операция не начинается: выбор календаря под ней мог бы смениться.
        private bool CanPreview => HasTarget && SelectedSource != null && !_isBusy && !_isLoadingOutlook;

        private bool CanCopy => _preview != null && _runner != null && _preview.Plan.CanApply && !_preview.Plan.IsEmpty && !_isBusy && !_isLoadingOutlook;

        private void SetSourceKind(SourceKind kind)
        {
            if (_sourceKind == kind || _isBusy || (UseOutlookTarget && kind == SourceKind.Ews))
            {
                return;
            }

            _sourceKind = kind;
            OnPropertyChanged(nameof(UseOutlook));
            OnPropertyChanged(nameof(UseEws));
            Invalidate();
            Refresh();
            SaveSettings();
            Auto?.Resume(); // источник сменили (например, был тот же ящик, что приёмник) — приостановленное продолжается
        }


        private Task PreviewAsync()
        {
            Operation = PreviewCoreAsync();
            return Operation;
        }

        private async Task PreviewCoreAsync()
        {
            ICopyDestination target = OpenDestination()!;
            ISourceCalendar source = SelectedSource!;
            if (!TryPeriod(target.TimeZone, out DateTime startUtc, out DateTime endUtc))
            {
                return;
            }

            string? sameMailbox = SameMailboxError();
            if (sameMailbox != null)
            {
                ValidationError = char.ToUpper(sameMailbox[0], RussianText.Culture) + sameMailbox.Substring(1) + " — выберите другой источник.";
                return;
            }

            ClearPreview();
            ClearResult();
            Begin("Читаю календарь-приёмник…");
            var runner = new CopyRunner(source, target.CopyTarget, target.StopsBatch, _privacy.Value, target.NeedsAttention);
            try
            {
                CopyPreview preview = await runner
                    .PreviewAsync(startUtc, endUtc, _allowMassDelete, NewProgress(), _cancellation!.Token)
                    .ConfigureAwait(true);
                // Строки (тысячи — при первом копировании большого календаря) готовятся вне потока окна: оно не замирает.
                IReadOnlyList<CopyRow> rows = await Task.Run(() => CopyTexts.BuildRows(preview, target.TimeZone)).ConfigureAwait(true);
                _cancellation.Token.ThrowIfCancellationRequested();
                _preview = preview;
                _runner = runner;
                _previewDestination = target;
                Rows = rows;
                RaisePreview();
                _log?.Info("Предпросмотр копирования: " + runner.SourceLabel + " → " + target.TargetLabel
                    + " [" + OperationHistory.Period(_periodStart, _periodEnd) + "]: " + Summary, isProblem: !preview.Plan.CanApply);
            }
            catch (OperationCanceledException)
            {
                // Предпросмотр не открывается.
            }
#pragma warning disable CA1031 // Ошибка чтения показывается; при чтении ничего не меняется.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                Error = DescribeError(ex, target);
                Auto.ObserveManualFailure(ConnectionOutcome(target, ex, Error.Title));
                _log?.Info("Предпросмотр копирования не построен: " + Error.Title, isProblem: true);
            }
            finally
            {
                End();
            }
        }

        private Task CopyAsync()
        {
            Operation = CopyCoreAsync();
            return Operation;
        }

        private async Task CopyCoreAsync()
        {
            CopyPreview preview = _preview!;
            CopyRunner runner = _runner!;
            ICopyDestination target = _previewDestination!;
            SyncAction[] selected = _rows.Where(r => r.IsSelected).Select(r => r.Action).ToArray();
            if (selected.Length == 0)
            {
                ValidationError = "Не выбрано ни одного действия — отметьте нужные строки.";
                return;
            }

            if (!_dialogs.Ask("Скопировать?", CopyTexts.ConfirmationText(selected, runner.SourceLabel, target.TargetLabel), "Скопировать"))
            {
                return;
            }

            // Пока окно было открыто, предпросмотр мог устареть (сменили приёмник, источник): выполнять только свой.
            if (!ReferenceEquals(_preview, preview) || _isBusy)
            {
                ValidationError = "Данные изменились, пока открыт был вопрос, — постройте предпросмотр заново.";
                return;
            }

            ClearResult();
            _isWriting = true;
            Begin("Записываю в приёмник…");
            DateTime started = DateTime.UtcNow;
            string period = OperationHistory.Period(_periodStart, _periodEnd);
            _log?.Info("Копирование начато: " + runner.SourceLabel + " → " + target.TargetLabel + " [" + period + "], действий: " + selected.Length);
            CopyResult? result = null;
            try
            {
                result = await runner.RunAsync(preview, selected, NewProgress(), _cancellation!.Token).ConfigureAwait(true);
                string? incompleteSource = preview.Plan.DeletesSuppressedReason;
                Auto.ObserveManualFailure(AutoOutcome(result, target, incompleteSource));
                ShowResult(result, target, incompleteSource);
            }
#pragma warning disable CA1031 // Непредвиденная ошибка показывается; уже записанное останется в итоге следующего предпросмотра.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                ResultIsSuccess = false;
                ResultTitle = "Копирование прервано ошибкой";
                ResultText = "Постройте предпросмотр заново — уже записанное будет учтено.";
                Error = target.Describe(ex);
            }
            finally
            {
                // Предпросмотр израсходован: следующий запуск — по новому.
                _isWriting = false;
                ClearPreview();
                End();
            }

            OperationHistory.Write(_log, () => new OperationRecord(
                OperationKind.Copy,
                started,
                DateTime.UtcNow,
                result?.Cancelled == true ? OperationOutcome.Cancelled : ResultIsSuccess ? OperationOutcome.Success : OperationOutcome.Problem,
                runner.SourceLabel,
                target.TargetLabel,
                period,
                result?.Created ?? 0,
                result?.Updated ?? 0,
                result?.Deleted ?? 0,
                result?.Failures.Count ?? 0,
                ResultTitle ?? string.Empty,
                OperationHistory.Details(ResultText, Error)));
        }

        private void ShowResult(CopyResult result, ICopyDestination target, string? incompleteSource)
        {
            string done = result.Done == 0 && incompleteSource != null
                ? "Нет подтверждённых изменений." : CopyTexts.DescribeDone(result);
            var text = new StringBuilder(done);
            if (result.RefusedReason != null)
            {
                ResultIsSuccess = false;
                ResultTitle = "Копирование не выполнялось";
                ResultText = result.RefusedReason;
                return;
            }

            if (result.Failures.Count > 0)
            {
                text.Append("\n\nНе удалось (").Append(RussianText.Number(result.Failures.Count)).Append("):");
                CopyFailure last = result.Failures[result.Failures.Count - 1];
                bool includeFatal = result.Failures.Count > 20 && ReferenceEquals(last.Exception, result.Fatal);
                IEnumerable<CopyFailure> shown = result.Failures.Take(includeFatal ? 19 : 20);
                if (includeFatal)
                {
                    shown = shown.Concat(new[] { last });
                }

                foreach (CopyFailure failure in shown)
                {
                    string subject = failure.Action.Source?.Subject ?? failure.Action.Copy?.Subject ?? "(без темы)";
                    UserMessage error = target.Describe(failure.Exception);
                    text.Append("\n• ").Append(subject.Replace('\r', ' ').Replace('\n', ' ')).Append(" — ").Append(error.Title)
                        .Append(" [").Append(failure.Action.Kind).Append(" / ").Append(failure.Action.Reason)
                        .Append(", ").Append(failure.FailedUtc.ToString("HH:mm:ss.fff 'UTC'", System.Globalization.CultureInfo.InvariantCulture)).Append(']');
                    if (error.Details != null)
                    {
                        // Одна строка журнала на событие: цепочка исключений не расходует лимит строк подробностей.
                        string details = error.Details.Replace("\r\n", "\n").Replace('\r', '\n').Replace('\n', ' ');
                        text.Append(' ').Append(details.Length <= 3000 ? details : details.Substring(0, 3000) + "…");
                    }
                }

                if (result.Failures.Count > 20)
                {
                    text.Append("\n• …и ещё ").Append(RussianText.Number(result.Failures.Count - 20));
                }
            }

            if (result.Fatal != null)
            {
                ResultIsSuccess = false;
                ResultTitle = target.IsInternalServerError(result.Fatal)
                    ? "Копирование остановлено внутренней ошибкой Exchange"
                    : "Копирование остановлено ошибкой подключения";
                text.Append("\nОстальные действия не запускались. Перед повтором постройте новый предпросмотр.");
                Error = target.Describe(result.Fatal);
            }
            else if (result.Cancelled)
            {
                ResultIsSuccess = false;
                ResultTitle = "Остановлено";
                text.Append("\nОстальное не тронуто. Чтобы продолжить, постройте предпросмотр заново.");
            }
            else
            {
                ResultIsSuccess = result.Failures.Count == 0 && incompleteSource == null;
                ResultTitle = ResultIsSuccess ? "Готово" : "Готово, но не всё";
            }

            if (incompleteSource != null)
            {
                text.Append("\n\nИсточник прочитан не полностью: ").Append(incompleteSource)
                    .Append(" Копии отсутствующих в снимке событий не удалены.");
            }

            text.Append(CopyTexts.DescribeRemarks(result));
            ResultText = text.ToString();
        }


        private UserMessage DescribeError(Exception ex, ICopyDestination target)
        {
            UserMessage error = target.Describe(ex);
            return _sourceKind == SourceKind.Outlook && !(ex is OperationCanceledException) && error.Title == ErrorMessages.For(Core.Errors.OperationErrorKind.Unknown).Title
                ? new UserMessage("Не удалось прочитать календарь Outlook или приёмник", "Проверьте, что Outlook открыт и не показывает окно, затем повторите.", error.Details ?? ex.Message)
                : error;
        }

        private bool TryPeriod(TargetTimeZone zone, out DateTime startUtc, out DateTime endUtc)
        {
            startUtc = endUtc = default;
            ValidationError = null;
            if (_periodStart is null || _periodEnd is null)
            {
                ValidationError = "Укажите первый и последний день периода.";
                return false;
            }

            if (_periodEnd < _periodStart)
            {
                ValidationError = "Последний день периода раньше первого.";
                return false;
            }

            if (_periodStart < TargetTimeZone.MinPeriodDate || _periodEnd > TargetTimeZone.MaxPeriodDate)
            {
                ValidationError = "Даты периода должны быть в пределах 1601–4500 годов.";
                return false;
            }

            (startUtc, endUtc) = zone.PeriodFromLocalDates(_periodStart.Value, _periodEnd.Value);
            return true;
        }

        private void SetPeriod(DateTime start, DateTime end)
        {
            LeaveAllTime();
            PeriodStart = start;
            PeriodEnd = end;
        }

        /// <summary>
        /// Включить или выключить «всё время»: на экране — границы нового периода (весь допустимый диапазон или прежние
        /// дни назад и вперёд от сегодня), предпросмотр сбрасывается, выбор запоминается.
        /// </summary>
        private void SwitchAllTime(bool allTime)
        {
            _allTime = allTime;
            (DateTime first, DateTime last) = CurrentSettings().Window(_today());
            ShowPeriod(first, last);
            OnPropertyChanged(nameof(IsAllTime));
            Invalidate();
            SaveSettings();
            Refresh();
        }

        private void LeaveAllTime()
        {
            if (_allTime)
            {
                SwitchAllTime(false);
            }
        }

        private void Select(bool selected)
        {
            foreach (CopyRow row in _rows)
            {
                row.IsSelected = selected;
            }
        }

        private IProgress<CopyProgress> NewProgress()
        {
            return new Progress<CopyProgress>(p =>
            {
                ProgressMaximum = p.Total;
                ProgressValue = Math.Min(p.Completed, p.Total);
                if (_isStopping)
                {
                    return;
                }

                switch (p.Stage)
                {
                    case CopyStage.ReadingTarget:
                        ProgressText = "Читаю календарь-приёмник…";
                        break;
                    case CopyStage.ReadingSource:
                        ProgressText = p.Completed > 0 ? "Читаю источник: " + RussianText.Number(p.Completed) : "Читаю источник…";
                        break;
                    default:
                        ProgressText = "Записываю: " + RussianText.Number(p.Completed) + " из " + RussianText.Number(p.Total);
                        break;
                }
            });
        }

        private void Begin(string text)
        {
            Error = null;
            ValidationError = null;
            _isStopping = false;
            ProgressText = text;
            ProgressValue = 0;
            ProgressMaximum = 0;
            _cancellation = new CancellationTokenSource();
            IsBusy = true;
        }

        private void End()
        {
            _cancellation?.Dispose();
            _cancellation = null;
            _isStopping = false;
            ProgressText = string.Empty;
            IsBusy = false;
        }

        private void Invalidate()
        {
            ValidationError = null;
            if (_preview != null)
            {
                ClearPreview();
            }
        }

        private void ClearPreview()
        {
            _preview = null;
            _runner = null;
            _previewDestination = null;
            Rows = Array.Empty<CopyRow>();
            RaisePreview();
        }

        private void ClearResult()
        {
            ResultTitle = null;
            ResultText = null;
            ResultIsSuccess = false;
            Error = null;
        }

        private void RaisePreview()
        {
            OnPropertyChanged(nameof(HasPreview));
            OnPropertyChanged(nameof(Summary));
            OnPropertyChanged(nameof(NothingToDo));
            OnPropertyChanged(nameof(BlockReason));
            OnPropertyChanged(nameof(IsBlocked));
            OnPropertyChanged(nameof(SuppressedReason));
            OnPropertyChanged(nameof(ConflictText));
            OnPropertyChanged(nameof(WarningsText));
            Categories = _preview is null ? Array.Empty<CategoryRow>() : _preview.Categories.Select(c => new CategoryRow(c)).ToArray();
            OnPropertyChanged(nameof(Categories));
            OnPropertyChanged(nameof(HasCategories));
            OnPropertyChanged(nameof(CategoriesHeader));
            OnPropertyChanged(nameof(UnchangedCount));
            Refresh();
        }

        private void Refresh()
        {
            RefreshOutlookCommand.RaiseCanExecuteChanged();
            FindOutlookCalendarCommand.RaiseCanExecuteChanged();
            PreviewCommand.RaiseCanExecuteChanged();
            CopyCommand.RaiseCanExecuteChanged();
            StopCommand.RaiseCanExecuteChanged();
            SelectAllCommand.RaiseCanExecuteChanged();
            SelectNoneCommand.RaiseCanExecuteChanged();
            SetRecentCommand.RaiseCanExecuteChanged();
            SetThisYearCommand.RaiseCanExecuteChanged();
            SetAllTimeCommand.RaiseCanExecuteChanged();
            ChooseDatesCommand.RaiseCanExecuteChanged();
        }

        private void ThrowIfBusy()
        {
            if (_isBusy)
            {
                throw new InvalidOperationException("Нельзя сменить подключение во время операции.");
            }
        }
    }
}
