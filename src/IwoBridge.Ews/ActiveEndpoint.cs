using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using IwoBridge.Ews.Mapping;
using Microsoft.Exchange.WebServices.Data;
using Task = System.Threading.Tasks.Task;

namespace IwoBridge.Ews
{
    /// <summary>Рабочий адрес, общая очередь чтения и записи, освобождение только собственного HTTP-пула.</summary>
    internal sealed class ActiveEndpoint
    {
        private readonly Action? _closeConnections;
        private readonly Timer? _idleTimer;
        private readonly TimeSpan _idleTimeout;
        private readonly Stopwatch _idle = new Stopwatch();
        private int _index;
        private int _closed;
        private bool _storeLimit; // Читается и меняется только под Gate.

        public ActiveEndpoint()
        {
        }

        public ActiveEndpoint(TimeSpan idleTimeout, Action closeConnections)
        {
            _idleTimeout = idleTimeout;
            _closeConnections = closeConnections ?? throw new ArgumentNullException(nameof(closeConnections));
            _idleTimer = new Timer(CloseAfterIdle, null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        }

        public SemaphoreSlim Gate { get; } = new SemaphoreSlim(1, 1);

        public int Index
        {
            get => Volatile.Read(ref _index);
            set => Volatile.Write(ref _index, value);
        }

        public void ThrowIfUnavailable()
        {
            if (Volatile.Read(ref _closed) != 0)
            {
                throw new ObjectDisposedException(nameof(EwsTarget));
            }

            if (_storeLimit)
            {
                throw new EwsItemErrorException(ServiceError.ErrorTooManyObjectsOpened,
                    "Подключение остановлено после отказа Exchange. После устранения причины откройте его заново.");
            }
        }

        // Только под Gate, после ответа. Проверка следующего запроса и закрытие пула используют этот же Gate.
        public void RequestFinished(bool storeLimit, bool recycle)
        {
            _storeLimit |= storeLimit;
            if (Volatile.Read(ref _closed) != 0)
            {
                return; // Dispose закроет пул под Gate.
            }

            if (storeLimit || recycle)
            {
                _idle.Reset();
                _idleTimer?.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
                CloseConnections();
            }
            else if (_idleTimer != null)
            {
                _idle.Restart();
                _idleTimer.Change(_idleTimeout, Timeout.InfiniteTimeSpan);
            }
        }

        private void CloseAfterIdle(object? state)
        {
            if (!Gate.Wait(0))
            {
                return; // Запрос в работе сам переустановит таймер по завершении.
            }

            try
            {
                if (Volatile.Read(ref _closed) != 0 || !_idle.IsRunning)
                {
                    return;
                }

                // Обработчик мог уже попасть в очередь до нового запроса: проверяем фактический простой.
                TimeSpan remaining = _idleTimeout - _idle.Elapsed;
                if (remaining > TimeSpan.Zero)
                {
                    _idleTimer!.Change(remaining, Timeout.InfiniteTimeSpan);
                    return;
                }

                _idle.Reset();
                CloseConnections();
            }
            finally
            {
                Gate.Release();
            }
        }

        public void CloseWhenIdle(Action releaseTrust)
        {
            if (Interlocked.Exchange(ref _closed, 1) == 0)
            {
                _ = DrainAsync(releaseTrust);
            }
        }

        private async Task DrainAsync(Action releaseTrust)
        {
            await Gate.WaitAsync().ConfigureAwait(false);
            try
            {
                _idleTimer?.Dispose();
                CloseConnections();
                releaseTrust();
            }
            finally
            {
                Gate.Release();
            }
        }

        private void CloseConnections()
        {
            try
            {
                _closeConnections?.Invoke();
            }
#pragma warning disable CA1031 // Очистка пула не должна завершать процесс на потоке таймера.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                Trace.TraceWarning("Не удалось закрыть неактивные соединения EWS: " + ex.GetType().Name);
            }
        }
    }
}
