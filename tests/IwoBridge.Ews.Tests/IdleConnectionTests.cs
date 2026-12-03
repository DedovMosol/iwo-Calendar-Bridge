using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Exchange.WebServices.Data;
using Xunit;
using Task = System.Threading.Tasks.Task;

namespace IwoBridge.Ews.Tests
{
    public sealed class IdleConnectionTests
    {
        [Fact]
        public async Task IdlePool_ClosesAndNextRequestCanRun()
        {
            var reaped = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var active = new ActiveEndpoint(TimeSpan.FromMilliseconds(100), () => reaped.TrySetResult(true));
            var channel = Channel(active);
            try
            {
                Assert.Equal(1, await channel.RunAsync(_ => 1, CancellationToken.None));
                Assert.Same(reaped.Task, await Task.WhenAny(reaped.Task, Task.Delay(5000)));
                Assert.Equal(2, await channel.RunAsync(_ => 2, CancellationToken.None));
            }
            finally
            {
                active.CloseWhenIdle(() => { });
            }
        }

        [Fact]
        public async Task Dispose_DrainsActiveRequest_BeforeClosingAndReleasingTrust()
        {
            var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var stored = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            int closed = 0;
            var active = new ActiveEndpoint(TimeSpan.FromMinutes(2), () => Interlocked.Increment(ref closed));
            var channel = Channel(active);
            using (var finish = new ManualResetEventSlim())
            {
                System.Threading.Tasks.Task<int> request = channel.RunAsync(_ =>
                {
                    entered.SetResult(true);
                    Assert.True(finish.Wait(TimeSpan.FromSeconds(10)));
                    return 7;
                }, CancellationToken.None);
                try
                {
                    await entered.Task;
                    active.CloseWhenIdle(() => stored.TrySetResult(true));
                    Assert.Equal(0, Volatile.Read(ref closed));
                    Assert.False(stored.Task.IsCompleted);
                }
                finally
                {
                    finish.Set();
                    Assert.Equal(7, await request);
                }

                Assert.Same(stored.Task, await Task.WhenAny(stored.Task, Task.Delay(5000)));
                Assert.Equal(1, Volatile.Read(ref closed));
                await Assert.ThrowsAsync<ObjectDisposedException>(() => channel.RunAsync(_ => 8, CancellationToken.None));
            }
        }

        private static EwsChannel Channel(ActiveEndpoint active) =>
            new EwsChannel(new[] { new ExchangeService(ExchangeVersion.Exchange2007_SP1) }, null, active);
    }
}
