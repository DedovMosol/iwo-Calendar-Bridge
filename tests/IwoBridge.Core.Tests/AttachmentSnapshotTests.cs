using System;
using IwoBridge.Core.Sync;
using Xunit;

namespace IwoBridge.Core.Tests
{
    public sealed class AttachmentSnapshotTests
    {
        [Fact]
        public void SameNameAndLengthWithDifferentBytes_IsRejectedWhenPreviewHasFingerprint()
        {
            byte[] original = { 1, 2, 3 };
            var expected = new[] { new SyncAttachment("image.png", original.Length, MapiRtf.Fingerprint(original)) };
            var actual = new[] { new AttachmentContent("image.png", new byte[] { 3, 2, 1 }, "synthetic-cid") };

            Assert.Throws<InvalidOperationException>(() => AttachmentSnapshot.RequireMatch(expected, actual));
        }

        [Fact]
        public void MissingFileRejectedAndTwoEqualNamesAreMatchedByBytes()
        {
            var first = new AttachmentContent("same.bin", new byte[] { 1 });
            var second = new AttachmentContent("same.bin", new byte[] { 2 });
            var expected = new[]
            {
                new SyncAttachment(first.Name, first.Content.LongLength, MapiRtf.Fingerprint(first.Content)),
                new SyncAttachment(second.Name, second.Content.LongLength, MapiRtf.Fingerprint(second.Content)),
            };

            Assert.Throws<InvalidOperationException>(() => AttachmentSnapshot.RequireMatch(expected, new[] { first }));
            Assert.Same(second, AttachmentSnapshot.RequireMatch(expected, new[] { second, first })[0]);
        }
    }
}
