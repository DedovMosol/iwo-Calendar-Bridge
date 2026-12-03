using System;
using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace IwoBridge.Outlook
{
    /// <summary>
    /// Отдельный поток STA для всех вызовов Outlook. Объектная модель Outlook однопоточна: вызовы из
    /// пула потоков дают RPC_E_WRONG_THREAD и зависания. Поток один на сеанс, вызовы идут по очереди.
    /// На потоке зарегистрирован фильтр сообщений COM: «Outlook занят» (RPC_E_CALL_REJECTED, SERVERCALL_RETRYLATER —
    /// например, открыт диалог или идёт синхронизация) не обрывает чтение, а повторяется через 250 мс, не дольше
    /// минуты.
    ///
    /// Сторож зависаний: вызов, который за отведённое время не вернулся и не продвинулся (<see cref="Touch"/>; Outlook
    /// показал окно и ждёт человека, «не отвечает»), завершается для вызывающего ошибкой <see cref="TimeoutException"/>,
    /// а поток помечается испорченным (<see cref="IsBroken"/>) — владелец заводит новый. Остановить зависший вызов COM нельзя; фоновой поток с ним
    /// дождётся Outlook или конца процесса и выходу программы не мешает. Отмена (<see cref="CancellationToken"/>)
    /// снимает ожидание сразу: задача, поставленная в очередь, но ещё не начатая, не выполняется вовсе.
    /// </summary>
    internal sealed class StaWorker : IDisposable
    {
        [ThreadStatic]
        private static StaWorker? _current;

        private readonly BlockingCollection<Action> _queue = new BlockingCollection<Action>();
        private readonly Thread _thread;
        private int _broken;
        private int _disposed;
        private int _writing;

        // Сторож вызова, который выполняется сейчас (только в потоке исполнителя): Touch продлевает его срок.
        private Timer? _running;
        private TimeSpan _runningTimeout;

        public StaWorker()
        {
            _thread = new Thread(Loop) { IsBackground = true, Name = "Outlook (STA)" };
            _thread.SetApartmentState(ApartmentState.STA);
            _thread.Start();
        }

        /// <summary>Вызов завис дольше отведённого — поток занят им, новые вызовы надо отдавать новому потоку.</summary>
        public bool IsBroken => Volatile.Read(ref _broken) != 0;

        /// <summary>Поток ещё жив (зависший вызов не вернулся или очередь не разобрана).</summary>
        public bool IsAlive => _thread.IsAlive;

        // После таймаута записи результат неизвестен. Новый поток не должен читать старый снимок, пока она ещё идёт.
        public bool IsWriting => Volatile.Read(ref _writing) != 0;

        /// <summary>
        /// Объект Outlook этого потока. Принадлежит его апартаменту: читается и меняется только в вызовах этого
        /// исполнителя — зависший поток и его замена не делят один объект.
        /// </summary>
        public object? App { get; set; }

        // Вызывается только в STA, которому принадлежит объект Outlook.
        public void ReleaseApplication()
        {
            object? app = App;
            App = null;
            Com.Release(app);
        }

        /// <summary>
        /// Вызов идёт и продвигается (прочитан очередной элемент): срок сторожа отсчитывается заново. Долгое чтение
        /// большого календаря не принимается за зависание; зависанием считается только остановка. Вне потока
        /// исполнителя ничего не делает.
        /// </summary>
        public static void Touch()
        {
            StaWorker? worker = _current;
            Timer? running = worker?._running;
            if (running != null)
            {
                Rearm(running, worker!._runningTimeout);
            }
        }

        /// <summary>Сторож мог уже сработать или быть освобождён (вызов завершён отменой) — тогда продлевать нечего.</summary>
        private static void Rearm(Timer timer, TimeSpan due)
        {
            try
            {
                timer.Change(due, Timeout.InfiniteTimeSpan);
            }
            catch (ObjectDisposedException)
            {
            }
        }

        public Task<T> RunAsync<T>(Func<T> work, TimeSpan timeout, CancellationToken cancellationToken, bool writing = false)
        {
            var done = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
            if (cancellationToken.IsCancellationRequested)
            {
                done.SetCanceled();
                return done.Task;
            }

            // Сторож: таймер и отмена только завершают задачу вызывающего; сам вызов COM прервать нельзя. Срок
            // отсчитывается от постановки в очередь (вызов за зависшим не ждёт вечно), с начала выполнения — заново.
            var watchdog = new Timer(
                _ =>
                {
                    if (done.TrySetException(new TimeoutException(
                        "Outlook не отвечает дольше " + (int)timeout.TotalMinutes + " мин. Возможно, в нём открыто окно с вопросом "
                        + "(например, «Программа пытается получить доступ к данным»), — ответьте на него.")))
                    {
                        Interlocked.Exchange(ref _broken, 1);
                    }
                },
                null,
                timeout,
                Timeout.InfiniteTimeSpan);
            CancellationTokenRegistration cancel = cancellationToken.Register(() => done.TrySetCanceled());
            done.Task.ContinueWith(
                _ =>
                {
                    watchdog.Dispose();
                    cancel.Dispose();
                },
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);

            try
            {
                _queue.Add(() =>
                {
                    if (writing)
                    {
                        Volatile.Write(ref _writing, 1);
                    }

                    try
                    {
                        if (done.Task.IsCompleted)
                        {
                            return; // отменено или вышел срок, пока ждало в очереди
                        }

                        Rearm(watchdog, timeout);
                        _running = watchdog;
                        _runningTimeout = timeout;
                        done.TrySetResult(work());
                    }
#pragma warning disable CA1031 // Исключение доставляется вызывающему через задачу.
                    catch (Exception ex)
#pragma warning restore CA1031
                    {
                        done.TrySetException(ex);
                    }
                    finally
                    {
                        _running = null;
                        if (writing)
                        {
                            Volatile.Write(ref _writing, 0);
                        }
                    }
                });
            }
            catch (InvalidOperationException)
            {
                done.TrySetException(new ObjectDisposedException(nameof(StaWorker)));
            }

            return done.Task;
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                _queue.CompleteAdding();
            }
        }

        private void Loop()
        {
            _current = this;
            MessageFilter.Register();
            try
            {
                foreach (Action action in _queue.GetConsumingEnumerable())
                {
                    action();
                }
            }
            finally
            {
                try
                {
                    ReleaseApplication();
                }
                finally
                {
                    MessageFilter.Revoke();
                    _queue.Dispose();
                }
            }
        }

        /// <summary>Фильтр сообщений COM: повтор вызова, который Outlook отклонил как «занят».</summary>
        private sealed class MessageFilter : IOleMessageFilter
        {
            private const int Retry = 250;
            private const int GiveUpAfterMs = 60000;
            private const int ServerCallRetryLater = 2;

            public static void Register()
            {
                CoRegisterMessageFilter(new MessageFilter(), out _);
            }

            public static void Revoke()
            {
                CoRegisterMessageFilter(null, out _);
            }

            int IOleMessageFilter.HandleInComingCall(int callType, IntPtr caller, int tickCount, IntPtr interfaceInfo) => 0;

            int IOleMessageFilter.RetryRejectedCall(IntPtr callee, int tickCount, int rejectType)
            {
                return rejectType == ServerCallRetryLater && tickCount < GiveUpAfterMs ? Retry : -1;
            }

            int IOleMessageFilter.MessagePending(IntPtr callee, int tickCount, int pendingType) => 2;

            [DllImport("Ole32.dll")]
            private static extern int CoRegisterMessageFilter(IOleMessageFilter? newFilter, out IOleMessageFilter oldFilter);
        }

        [ComImport]
        [Guid("00000016-0000-0000-C000-000000000046")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IOleMessageFilter
        {
            [PreserveSig]
            int HandleInComingCall(int callType, IntPtr caller, int tickCount, IntPtr interfaceInfo);

            [PreserveSig]
            int RetryRejectedCall(IntPtr callee, int tickCount, int rejectType);

            [PreserveSig]
            int MessagePending(IntPtr callee, int tickCount, int pendingType);
        }
    }

    /// <summary>Освобождение объектов COM Outlook — одно место для сеанса и источника (DRY).</summary>
    internal static class Com
    {
        /// <summary>
        /// Снять ровно одну ссылку, полученную от COM. Один RCW может использоваться несколькими получателями;
        /// FinalRelease обнулил бы и чужие ссылки. Локальные псевдонимы и заимствованные объекты сюда не передаются.
        /// </summary>
        public static void Release(object? com)
        {
            if (com != null && Marshal.IsComObject(com))
            {
                Marshal.ReleaseComObject(com);
            }
        }
    }
}
