using System;
using System.Runtime.InteropServices;
using IwoBridge.Outlook;
using Xunit;

namespace IwoBridge.Outlook.Tests
{
    /// <summary>cid вложения для EWS 2007 (ContentId, без IsInline).</summary>
    public sealed class OutlookAttachmentTests
    {
        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("   ")]
        [InlineData("<>")]
        public void NormalizeContentId_Empty_Null(object? value)
        {
            Assert.Null(OutlookSource.NormalizeContentId(value));
        }

        [Fact]
        public void OleAndFiles_AreCopied_LinksAreNot()
        {
            Assert.True(OutlookSource.IsCopied(1));
            Assert.True(OutlookSource.IsCopied(5));
            Assert.True(OutlookSource.IsCopied(6));
            Assert.False(OutlookSource.IsCopied(4));
            Assert.Equal("рис.bin", OutlookSource.AttachmentName("рис", 6));
        }

        [Fact]
        public void NormalizeContentId_StripsBrackets()
        {
            Assert.Equal("img001.png", OutlookSource.NormalizeContentId("<img001.png>"));
            Assert.Equal("img001.png", OutlookSource.NormalizeContentId("img001.png"));
        }

        [Theory]
        [InlineData("original.msg", "long name.msg", "Caption", "original.msg")]
        [InlineData(null, "long name.msg", "Caption", "long name.msg")]
        [InlineData(null, null, "Attached message", "Attached message.msg")]
        public void ReadAttachmentName_KeepsFileWhenOutlookFileNameIsUnavailable(
            string? file, string? mapi, string display, string expected)
        {
            Assert.Equal(expected, OutlookSource.ReadAttachmentName(new FakeAttachment(file, mapi, display), 5));
        }

        [Fact]
        public void ReadAttachmentName_NoName_RefusesPartialCopy()
        {
            Assert.Throws<InvalidOperationException>(() => OutlookSource.ReadAttachmentName(new FakeAttachment(null, null, ""), 1));
        }

        [Fact]
        public void ReadAttachmentName_UnrelatedComFailure_IsNotHidden()
        {
            const int accessDenied = unchecked((int)0x80070005);
            var attachment = new FakeAttachment(null, "fallback.txt", "fallback", accessDenied);
            Assert.Equal(accessDenied, Assert.Throws<COMException>(() => OutlookSource.ReadAttachmentName(attachment, 1)).ErrorCode);
        }

        // Public fixtures: the dynamic binder in the Outlook project reads these as COM-like objects.
        public sealed class FakeAttachment
        {
            private readonly string? _file;
            private readonly int _fileError;

            public FakeAttachment(string? file, string? mapi, string display, int fileError = unchecked((int)0x80004005))
            {
                _file = file;
                _fileError = fileError;
                PropertyAccessor = new FakePropertyAccessor(mapi);
                DisplayName = display;
            }

            public string FileName => _file ?? throw new COMException("synthetic", _fileError);

            public string DisplayName { get; }

            public FakePropertyAccessor PropertyAccessor { get; }
        }

        public sealed class FakePropertyAccessor
        {
            private readonly string? _name;

            public FakePropertyAccessor(string? name) => _name = name;

            public string GetProperty(string property) =>
                property.EndsWith("0x3707001F", StringComparison.Ordinal) && _name != null
                    ? _name
                    : throw new COMException("synthetic", unchecked((int)0x8004010F));
        }
    }
}
