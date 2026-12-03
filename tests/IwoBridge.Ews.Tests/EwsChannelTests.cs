using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using IwoBridge.Ews.Mapping;
using Microsoft.Exchange.WebServices.Data;
using Xunit;
using Task = System.Threading.Tasks.Task;

namespace IwoBridge.Ews.Tests
{
    /// <summary>
    /// Канал EWS: переход на резервный адрес. Чтение переходит при любой недоступности; неидемпотентная запись — только
    /// когда запрос точно не ушёл (иначе повтор на другом адресе создал бы второй экземпляр). Сеть не используется.
    /// </summary>
    public sealed class EwsChannelTests
    {
        private static ExchangeService[] TwoAddresses() => new[]
        {
            new ExchangeService(ExchangeVersion.Exchange2007_SP1),
            new ExchangeService(ExchangeVersion.Exchange2007_SP1),
        };

        private static Exception Wrapped(WebExceptionStatus status) =>
            new ServiceRequestException("The request failed.", new WebException("сбой", status));

        [Fact]
        public async Task Read_Timeout_FailsOverToAlternate()
        {
            ExchangeService[] services = TwoAddresses();
            var channel = new EwsChannel(services, null);
            var used = new List<ExchangeService>();

            int result = await channel.RunAsync(
                s =>
                {
                    used.Add(s);
                    return ReferenceEquals(s, services[0]) ? throw Wrapped(WebExceptionStatus.Timeout) : 1;
                },
                CancellationToken.None);

            Assert.Equal(1, result);
            Assert.Equal(new[] { services[0], services[1] }, used);
            Assert.Equal(1, channel.ActiveIndex);
        }

        [Theory]
        [InlineData(WebExceptionStatus.Timeout)]
        [InlineData(WebExceptionStatus.ReceiveFailure)]
        [InlineData(WebExceptionStatus.ConnectionClosed)]
        public async Task NonIdempotent_ResponseLost_NotRepeatedElsewhere(WebExceptionStatus status)
        {
            ExchangeService[] services = TwoAddresses();
            var channel = new EwsChannel(services, null);
            int calls = 0;

            await Assert.ThrowsAsync<ServiceRequestException>(() => channel.RunOnceNonIdempotentAsync<int>(
                s =>
                {
                    calls++;
                    throw Wrapped(status);
                },
                CancellationToken.None));

            Assert.Equal(1, calls);
            Assert.Equal(0, channel.ActiveIndex);
        }

        [Theory]
        [InlineData(WebExceptionStatus.ConnectFailure)]
        [InlineData(WebExceptionStatus.NameResolutionFailure)]
        public async Task NonIdempotent_NotSent_GoesToAlternate(WebExceptionStatus status)
        {
            ExchangeService[] services = TwoAddresses();
            var channel = new EwsChannel(services, null);

            int result = await channel.RunOnceNonIdempotentAsync(
                s => ReferenceEquals(s, services[0]) ? throw Wrapped(status) : 7,
                CancellationToken.None);

            Assert.Equal(7, result);
            Assert.Equal(1, channel.ActiveIndex);
        }

        [Fact]
        public async Task SharedEndpoint_SecondChannelStartsOnWorkingAddress()
        {
            var active = new ActiveEndpoint();
            ExchangeService[] readServices = TwoAddresses();
            ExchangeService[] writeServices = TwoAddresses();
            var read = new EwsChannel(readServices, null, active);
            var write = new EwsChannel(writeServices, null, active);
            await read.RunAsync(s => ReferenceEquals(s, readServices[0]) ? throw Wrapped(WebExceptionStatus.ConnectFailure) : 0, CancellationToken.None);

            ExchangeService? used = null;
            await write.RunAsync(s => { used = s; return 0; }, CancellationToken.None);

            Assert.Same(writeServices[1], used);
        }

        [Fact]
        public async Task SharedEndpoint_WriteWaitsForRead_AndCanCancelWhileQueued()
        {
            var active = new ActiveEndpoint();
            var read = new EwsChannel(TwoAddresses(), null, active);
            var write = new EwsChannel(TwoAddresses(), null, active);
            var entered = new System.Threading.Tasks.TaskCompletionSource<bool>(System.Threading.Tasks.TaskCreationOptions.RunContinuationsAsynchronously);
            using (var release = new ManualResetEventSlim())
            using (var cancel = new CancellationTokenSource())
            {
                Task readTask = read.RunAsync(_ =>
                {
                    entered.SetResult(true);
                    Assert.True(release.Wait(TimeSpan.FromSeconds(10)));
                }, CancellationToken.None);
                try
                {
                    await entered.Task;
                    System.Threading.Tasks.Task<int> queued = write.RunAsync(_ => 1, cancel.Token);
                    Assert.False(queued.IsCompleted);
                    cancel.Cancel();
                    await Assert.ThrowsAnyAsync<OperationCanceledException>(() => queued);
                }
                finally
                {
                    release.Set();
                    await readTask;
                }
            }

            Assert.Equal(2, await write.RunAsync(_ => 2, CancellationToken.None));
        }

        [Fact]
        public async Task ExplicitStoreLimit_ClosesOwnPoolAndBlocksQueuedRequestWithoutFailover()
        {
            int closes = 0;
            int attempts = 0;
            var active = new ActiveEndpoint(TimeSpan.FromMinutes(2), () => Interlocked.Increment(ref closes));
            var read = new EwsChannel(TwoAddresses(), null, active);
            var write = new EwsChannel(TwoAddresses(), null, active);
            var started = new System.Threading.Tasks.TaskCompletionSource<bool>(System.Threading.Tasks.TaskCreationOptions.RunContinuationsAsynchronously);
            using (var finish = new ManualResetEventSlim())
            {
                try
                {
                    Task first = read.RunAsync<int>(_ =>
                    {
                        Interlocked.Increment(ref attempts);
                        started.SetResult(true);
                        Assert.True(finish.Wait(TimeSpan.FromSeconds(10)));
                        throw new EwsItemErrorException(ServiceError.ErrorTooManyObjectsOpened, "synthetic Store limit");
                    }, CancellationToken.None);
                    Assert.Same(started.Task, await Task.WhenAny(started.Task, Task.Delay(5000)));
                    Task queued = write.RunOnceNonIdempotentAsync(_ => Interlocked.Increment(ref attempts), CancellationToken.None);
                    Assert.False(queued.IsCompleted);
                    Assert.Equal(0, Volatile.Read(ref closes));

                    finish.Set();
                    await Assert.ThrowsAsync<EwsItemErrorException>(() => first);
                    EwsItemErrorException stopped = await Assert.ThrowsAsync<EwsItemErrorException>(() => queued);

                    Assert.Equal(ServiceError.ErrorTooManyObjectsOpened, stopped.ErrorCode);
                    Assert.Equal(1, attempts);
                    Assert.Equal(1, closes);
                    Assert.Equal(0, active.Index);
                }
                finally
                {
                    finish.Set();
                    active.CloseWhenIdle(() => { });
                }
            }
        }

        [Fact]
        public async Task InternalError_ClosesOwnPool_WithoutBlockingFreshRead()
        {
            int closes = 0;
            int attempts = 0;
            var active = new ActiveEndpoint(TimeSpan.FromMinutes(2), () => Interlocked.Increment(ref closes));
            var channel = new EwsChannel(TwoAddresses(), null, active);
            try
            {
                await Assert.ThrowsAsync<EwsItemErrorException>(() => channel.RunOnceNonIdempotentAsync<int>(_ =>
                {
                    attempts++;
                    throw new EwsItemErrorException(ServiceError.ErrorInternalServerError, "synthetic save failure");
                }, CancellationToken.None));
                Assert.Equal(1, attempts);
                Assert.Equal(1, closes);
                Assert.Equal(7, await channel.RunAsync(_ => 7, CancellationToken.None));
            }
            finally
            {
                active.CloseWhenIdle(() => { });
            }
        }

        [Fact]
        public void IsNotSent_RecognizesSocketRefusal_NotTimeout()
        {
            Assert.True(EwsErrorMapper.IsNotSent(new ServiceRequestException("x", new WebException("x", new SocketException((int)SocketError.ConnectionRefused), WebExceptionStatus.UnknownError, null))));
            Assert.False(EwsErrorMapper.IsNotSent(new TimeoutException()));
            Assert.False(EwsErrorMapper.IsNotSent(Wrapped(WebExceptionStatus.SendFailure)));
        }
    }
}
