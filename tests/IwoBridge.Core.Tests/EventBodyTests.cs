using IwoBridge.Core.Sync;
using Xunit;

namespace IwoBridge.Core.Tests
{
    public sealed class EventBodyTests
    {
        [Fact]
        public void LooksLikeHtml_Tags_NotPlainText()
        {
            Assert.True(EventBody.LooksLikeHtml("<html><body>x</body></html>"));
            Assert.False(EventBody.LooksLikeHtml("plain"));
        }

        [Theory]
        [InlineData("<b>Жирный текст</b>", true)]
        [InlineData(" <EM class=\"title\">Заголовок</EM>", true)]
        [InlineData("<item123> обычный текст", false)]
        [InlineData("<id@example.test> обычный текст", false)]
        [InlineData("<bigtext> обычный текст", false)]
        public void LooksLikeHtml_MatchesTagBoundary(string body, bool expected) =>
            Assert.Equal(expected, EventBody.LooksLikeHtml(body));

        [Fact]
        public void ToPlainText_StripsTags_KeepsBreaks()
        {
            Assert.Equal("hello", EventBody.ToPlainText("<html><body>hello</body></html>"));
            Assert.Equal("A & B", EventBody.ToPlainText("<div>A &amp; B</div>"));
        }
    }
}
