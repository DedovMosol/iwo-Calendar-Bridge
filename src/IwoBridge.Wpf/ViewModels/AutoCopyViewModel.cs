using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using IwoBridge.App.Configuration;
using IwoBridge.Wpf.Mvvm;
using IwoBridge.Wpf.Services;
using IwoBridge.Wpf.Text;

namespace IwoBridge.Wpf.ViewModels
{
    /// <summary>Интервал автокопирования в списке: «30 минут», «1 час», «сутки».</summary>
    public sealed class IntervalOption
    {
        internal IntervalOption(int minutes)
        {
            Minutes = minutes;

            // Читается после «раз в»: «раз в 5 минут», «раз в час», «раз в сутки».
            Label = minutes == 1440 ? "сутки"
                : minutes == 60 ? "час"
                : minutes % 60 == 0 ? RussianText.Count(minutes / 60, "час", "часа", "часов")
                : RussianText.Count(minutes, "минуту", "минуты", "минут");
        }

        public int Minutes { get; }

        public string Label { get; }
    }

    /// <summary>Итог одного автоматического запуска — для строки состояния и уведомления.</summary>
    public sealed class AutoRunOutcome
    {
        /// <param name="needsAttention">Ошибка, которую исправит только человек (вход, права): расписание приостанавливается.</param>
        public AutoRunOutcome(string summary, bool isProblem, bool skipped = false, bool needsAttention = false,
            bool waitForServerRecovery = false, bool cancelled = false)
        {
            Summary = summary;
            IsProblem = isProblem || needsAttention;
            Skipped = skipped;
            NeedsAttention = needsAttention;
            WaitForServerRecovery = waitForServerRecovery;
            Cancelled = cancelled;
        }

        public bool NeedsAttention { get; }

        public bool Cancelled { get; }

        public bool WaitForServerRecovery { get; }

        /// <summary>Коротко: «создано 2, удалено копий 1» или «нет связи с сервером».</summary>
        public string Summary { get; }

        /// <summary>Ошибка или копирование не выполнено (нужно внимание человека).</summary>
        public bool IsProblem { get; }

        /// <summary>Не запускалось: идёт другая операция — повторится через минуту.</summary>
        public bool Skipped { get; }
    }

    /// <summary>
    /// Автокопирование «раз в N»: включение, интервал, автозапуск с Windows, состояние («следующее в…, последнее…»).
    /// Само копирование выполняет вкладка копирования (<c>run</c>) — здесь только расписание (SoC).
    ///
    /// Правила расписания:
    ///  - следующий запуск назначается после окончания текущего — запуски не накладываются;
    ///  - первый запуск — через минуту после включения или старта программы;
    ///  - идёт другая операция или открыт вопрос — повтор через минуту, а не через интервал;
    ///  - ошибка, которую исправит только человек (неверный пароль, нет прав, чужой сертификат), — расписание
    ///    приостанавливается до правки подключения (<see cref="Resume"/>): повтор неверного входа каждые N минут
    ///    заблокировал бы учётную запись;
    ///  - о проблемах сообщает <see cref="Problem"/> — окно показывает уведомление (одно на одну и ту же проблему);
    ///    об успешных запусках — только строка состояния, без всплывающих окон.
    /// </summary>
    public sealed class AutoCopyViewModel : ObservableObject, IDisposable
    {
        internal static readonly TimeSpan FirstDelay = TimeSpan.FromMinutes(1);
        internal static readonly TimeSpan BusyRetry = TimeSpan.FromMinutes(1);
        internal static readonly TimeSpan ServerRecoveryDelay = TimeSpan.FromMinutes(15);

        private readonly IOneShotTimer _timer;
        private readonly IAutostart? _autostart;
        private readonly Func<Task<AutoRunOutcome>> _run;
        private readonly Action _changed;
        private readonly Func<DateTime> _now;
        private readonly Func<TimeSpan> _elapsed;
        private bool _disposed;
        private bool _isEnabled;
        private IntervalOption _interval;
        private DateTime? _nextRun;
        private DateTime? _lastRun;
        private string? _lastSummary;
        private bool _lastIsProblem;
        private bool _isRunning;
        private string? _autostartError;
        private string? _pausedReason;
        private string? _lastProblem;
        private TimeSpan? _transientBackoff;
        private TimeSpan? _serverRecoveryUntil;

        /// <param name="run">Один автоматический запуск копирования.</param>
        /// <param name="changed">Настройки изменились — сохранить.</param>
        public AutoCopyViewModel(
            IOneShotTimer timer, IAutostart? autostart, Func<Task<AutoRunOutcome>> run, Action changed, bool enabled, int intervalMinutes,
            Func<DateTime>? now = null, Func<TimeSpan>? elapsed = null)
        {
            _timer = timer ?? throw new ArgumentNullException(nameof(timer));
            _autostart = autostart;
            _run = run ?? throw new ArgumentNullException(nameof(run));
            _changed = changed ?? throw new ArgumentNullException(nameof(changed));
            _now = now ?? (() => DateTime.Now);
            _elapsed = elapsed ?? (() => TimeSpan.FromSeconds((double)Stopwatch.GetTimestamp() / Stopwatch.Frequency));
            Intervals = CopySettings.Intervals.Select(m => new IntervalOption(m)).ToArray();
            _interval = Intervals.FirstOrDefault(i => i.Minutes == intervalMinutes) ?? Intervals.First(i => i.Minutes == 30);
            _timer.Elapsed += OnElapsed;
            RunNowCommand = new AsyncCommand(() => RunAsync(manual: true), CanRunNow);
            if (enabled)
            {
                _isEnabled = true;
                Arm(FirstDelay);
            }
        }

        /// <summary>Что-то пошло не так при автоматическом запуске — окно показывает уведомление.</summary>
        public event EventHandler<AutoRunOutcome>? Problem;

        /// <summary>«Скопировать сейчас» не выполнено сразу (идёт другая операция) — человеку сообщается, когда будет.</summary>
        public event EventHandler<string>? Postponed;

        public IReadOnlyList<IntervalOption> Intervals { get; }

        // Запуск, ожидающий Outlook, не получает снова разрешение, если расписание успели выключить и включить.
        internal int ScheduleRevision { get; private set; }

        /// <summary>Скопировать сейчас, не дожидаясь расписания (меню значка в области уведомлений).</summary>
        public AsyncCommand RunNowCommand { get; }

        public bool IsEnabled
        {
            get => _isEnabled;
            set
            {
                if (_disposed || !SetProperty(ref _isEnabled, value))
                {
                    return;
                }

                ScheduleRevision++;
                _pausedReason = null;
                _lastProblem = null;
                _transientBackoff = null;
                if (value)
                {
                    Arm(FirstDelay);
                }
                else
                {
                    _timer.Cancel();
                    _nextRun = null;
                }

                RaiseStatus();
                RunNowCommand.RaiseCanExecuteChanged();
                _changed();
            }
        }

        public IntervalOption Interval
        {
            get => _interval;
            set
            {
                if (value is null || !SetProperty(ref _interval, value))
                {
                    return;
                }

                if (_isEnabled && !_isRunning && _pausedReason is null)
                {
                    Arm(DueByInterval());
                }

                RaiseStatus();
                _changed();
            }
        }

        public int IntervalMinutes => _interval.Minutes;

        /// <summary>Автозапуск доступен (в демонстрационном режиме — нет).</summary>
        public bool CanAutostart => _autostart != null;

        public bool StartWithWindows
        {
            get => _autostart?.IsEnabled ?? false;
            set
            {
                if (_autostart is null || _autostart.IsEnabled == value)
                {
                    return;
                }

                try
                {
                    _autostart.Set(value);
                    AutostartError = null;
                }
#pragma warning disable CA1031 // Реестр недоступен (политика) — сообщить в окне, остальное работает.
                catch (Exception ex)
#pragma warning restore CA1031
                {
                    AutostartError = "Не удалось изменить автозапуск: " + ex.Message;
                }

                OnPropertyChanged(nameof(StartWithWindows));
            }
        }

        public string? AutostartError
        {
            get => _autostartError;
            private set => SetProperty(ref _autostartError, value);
        }

        public bool IsRunning
        {
            get => _isRunning;
            private set
            {
                if (SetProperty(ref _isRunning, value))
                {
                    RunNowCommand.RaiseCanExecuteChanged();
                }
            }
        }

        /// <summary>«Следующее — в 14:35. Последнее — 14:05: создано 2.» Пусто — автокопирование выключено.</summary>
        public string StatusText
        {
            get
            {
                if (!_isEnabled)
                {
                    return string.Empty;
                }

                if (_pausedReason != null)
                {
                    return "Автокопирование приостановлено: " + _pausedReason.TrimEnd('.')
                        + ". Устраните причину, затем включите расписание снова или сохраните исправленное подключение.";
                }

                var parts = new List<string>();
                if (_isRunning)
                {
                    parts.Add("Копирую…");
                }
                else if (_nextRun.HasValue)
                {
                    parts.Add("Следующее — " + When(_nextRun.Value) + ".");
                }

                if (_lastRun.HasValue)
                {
                    parts.Add("Последнее — " + When(_lastRun.Value) + ": " + _lastSummary + ".");
                }

                return "Автокопирование раз в " + _interval.Label + ". " + string.Join(" ", parts);
            }
        }

        public bool LastIsProblem => _lastIsProblem || _pausedReason != null;

        public bool IsPaused => _pausedReason != null;

        /// <summary>Подключение исправили — снять паузу и скопировать через минуту.</summary>
        public void Resume()
        {
            if (_pausedReason is null)
            {
                return;
            }

            _pausedReason = null;
            _lastProblem = null;
            OnPropertyChanged(nameof(IsPaused));
            OnPropertyChanged(nameof(LastIsProblem));
            Arm(FirstDelay);
            RaiseStatus();
            RunNowCommand.RaiseCanExecuteChanged();
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _timer.Elapsed -= OnElapsed;
            _timer.Dispose();
            RunNowCommand.RaiseCanExecuteChanged();
        }

        /// <summary>
        /// Компьютер проснулся или сменилось время: срок пересчитывается по интервалу от последнего запуска. Просроченный
        /// за сон запуск не выполняется сразу (сеть и VPN ещё не поднялись — было бы «нет связи»), а назначается через
        /// минуту. Не просроченный остаётся по расписанию: «раз в сутки» на ноутбуке, который просыпается пять раз за
        /// день, — по-прежнему раз в сутки.
        /// </summary>
        public void SystemResumed()
        {
            if (_isEnabled && !_isRunning && _pausedReason is null)
            {
                Arm(DueByInterval());
                RaiseStatus();
            }
        }

        /// <summary>
        /// Через сколько следующий запуск: интервал от последнего запуска, но не раньше чем через минуту. Запусков ещё не
        /// было — через минуту, как после включения.
        /// </summary>
        private TimeSpan DueByInterval()
        {
            if (_lastRun is null)
            {
                return FirstDelay;
            }

            TimeSpan due = _lastRun.Value + TimeSpan.FromMinutes(_interval.Minutes) - _now();
            return due < FirstDelay ? FirstDelay : due;
        }

        private TimeSpan RecoveryRemaining() => _serverRecoveryUntil is TimeSpan deadline ? deadline - _elapsed() : TimeSpan.Zero;

        /// <summary>Ошибка ручного предпросмотра или записи не должна спровоцировать немедленный запрос по расписанию.</summary>
        internal void ObserveManualFailure(AutoRunOutcome outcome)
        {
            if (_disposed || (!outcome.NeedsAttention && !outcome.WaitForServerRecovery))
            {
                return;
            }

            RememberRecovery(outcome);
            if (!_isEnabled)
            {
                return;
            }

            if (outcome.NeedsAttention)
            {
                Pause(outcome.Summary);
                OnPropertyChanged(nameof(LastIsProblem));
            }
            else if (!_isRunning && _pausedReason is null)
            {
                // Пауза — нижняя граница, а не повод ускорять уже назначенный запуск.
                Arm(_nextRun is DateTime next ? next - _now() : FirstDelay);
            }

            RaiseStatus();
        }

        private void RememberRecovery(AutoRunOutcome outcome)
        {
            if (outcome.WaitForServerRecovery)
            {
                _serverRecoveryUntil = _elapsed() + ServerRecoveryDelay;
            }
            else if (!outcome.IsProblem && !outcome.Cancelled && !outcome.Skipped)
            {
                _serverRecoveryUntil = null;
            }
        }

        private void Pause(string reason)
        {
            _transientBackoff = null;
            _pausedReason = reason;
            _timer.Cancel();
            _nextRun = null;
            OnPropertyChanged(nameof(IsPaused));
            RunNowCommand.RaiseCanExecuteChanged();
        }

        private async void OnElapsed(object? sender, EventArgs e)
        {
            // async void — только здесь, на границе с таймером; исключения run обрабатывает сам и возвращает итогом.
            await RunAsync(manual: false).ConfigureAwait(true);
        }

        private async Task RunAsync(bool manual)
        {
            if (!CanRunNow())
            {
                return;
            }

            TimeSpan remaining = RecoveryRemaining();
            if (!manual && remaining > TimeSpan.Zero)
            {
                Arm(remaining);
                return;
            }

            _timer.Cancel();
            _nextRun = null;
            IsRunning = true;
            RaiseStatus();
            AutoRunOutcome outcome;
            try
            {
                outcome = await _run().ConfigureAwait(true);
            }
#pragma warning disable CA1031 // Расписание не должно умирать от непредвиденной ошибки одного запуска.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                outcome = new AutoRunOutcome("ошибка: " + ex.Message, isProblem: true);
            }
            finally
            {
                IsRunning = false;
            }

            // Пока шёл запрос, пользователь мог выключить расписание или закрыть окно. Срок паузы
            // запоминаем и при выключенном расписании, чтобы включение не запустило запрос раньше срока.
            if (_disposed)
            {
                return;
            }

            RememberRecovery(outcome);
            if (!_isEnabled)
            {
                return;
            }

            if (outcome.Skipped)
            {
                Arm(BusyRetry);
                if (manual)
                {
                    Postponed?.Invoke(this, "Сейчас идёт другая операция или открыт вопрос — скопирую через минуту.");
                }
            }
            else
            {
                _lastRun = _now();
                _lastSummary = outcome.Summary;
                _lastIsProblem = outcome.IsProblem;
                if (outcome.NeedsAttention)
                {
                    Pause(outcome.Summary); // до правки подключения — без новых попыток входа
                }
                else if (outcome.IsProblem && !outcome.WaitForServerRecovery)
                {
                    // Для обрыва сети — 1, 2, 4 … мин до интервала. Действующая пауза Exchange остаётся нижней границей.
                    Arm(NextTransientDelay());
                }
                else
                {
                    _transientBackoff = null;
                    Arm(outcome.WaitForServerRecovery && _interval.Minutes < ServerRecoveryDelay.TotalMinutes
                        ? ServerRecoveryDelay : TimeSpan.FromMinutes(_interval.Minutes));
                }

                OnPropertyChanged(nameof(LastIsProblem));

                // Уведомление — один раз на одну и ту же проблему (закрытый на ночь Outlook не даст десятков окон).
                string? problem = outcome.IsProblem ? outcome.Summary : null;
                if (problem != null && problem != _lastProblem)
                {
                    Problem?.Invoke(this, outcome);
                }

                _lastProblem = problem;
            }

            RaiseStatus();
        }

        private TimeSpan NextTransientDelay()
        {
            TimeSpan interval = TimeSpan.FromMinutes(_interval.Minutes);
            TimeSpan wait = _transientBackoff ?? FirstDelay;
            if (wait > interval)
            {
                wait = interval;
            }

            TimeSpan doubled = TimeSpan.FromTicks(wait.Ticks * 2);
            _transientBackoff = doubled > interval ? interval : doubled;
            return wait;
        }

        private bool CanRunNow() => !_disposed && _isEnabled && !_isRunning && _pausedReason is null;

        private void Arm(TimeSpan due)
        {
            if (_disposed || !_isEnabled || _pausedReason != null)
            {
                return;
            }

            // Время Windows может измениться; срок восстановления считаем по монотонным часам.
            TimeSpan remaining = RecoveryRemaining();
            if (remaining > due)
            {
                due = remaining;
            }

            _nextRun = _now() + due;
            _timer.Schedule(due);
        }

        private string When(DateTime moment) =>
            moment.Date == _now().Date
                ? "в " + moment.ToString("HH:mm", CultureInfo.InvariantCulture)
                : moment.ToString("dd.MM в HH:mm", CultureInfo.InvariantCulture);

        private void RaiseStatus() => OnPropertyChanged(nameof(StatusText));
    }
}
