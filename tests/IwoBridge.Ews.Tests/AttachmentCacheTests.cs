using System.Collections.Generic;
using IwoBridge.Core.Sync;
using Xunit;

namespace IwoBridge.Ews.Tests
{
    public sealed class AttachmentCacheTests
    {
        [Fact]
        public void ManyAttachments_DoNotAccumulateUnbounded_AcrossPreviews()
        {
            var cache = new AttachmentCache();
            // Не держим ссылки на исходные массивы: память измеряет ограничение самого кэша, не heap процесса.
            for (int cycle = 0; cycle < 4; cycle++)
            {
                long retained = 0;
                for (int i = 0; i < 20; i++)
                {
                    cache.Remember("item-" + i, File(1024 * 1024));
                }

                for (int i = 0; i < 20; i++)
                {
                    if (cache.Find("item-" + i) is IReadOnlyList<AttachmentContent> files)
                    {
                        retained += files[0].Content.LongLength;
                    }
                }

                Assert.InRange(retained, 1, AttachmentCache.DefaultByteBudget);
                cache.Clear();
                Assert.Null(cache.Find("item-0"));
            }
        }

        [Fact]
        public void ReplaceOrConsumeEntry_ReleasesItsBudget()
        {
            var cache = new AttachmentCache(256);
            cache.Remember("a", File(128));
            cache.Remember("b", File(128));
            Assert.Null(cache.Find("b"));

            cache.Remember("a", File(256)); // Старые байты тоже не должны оставаться доступными.
            Assert.Null(cache.Find("a"));
            cache.Remember("b", File(128));
            Assert.Single(cache.Take("b")!);
            Assert.Null(cache.Take("b"));

            cache.Remember("c", File(128));
            Assert.NotNull(cache.Find("c"));
        }

        private static IReadOnlyList<AttachmentContent> File(int bytes) => new[] { new AttachmentContent("a", new byte[bytes]) };
    }
}
