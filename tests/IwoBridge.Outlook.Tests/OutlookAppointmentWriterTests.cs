using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using IwoBridge.Core.Model;
using IwoBridge.Core.Sync;
using Xunit;

namespace IwoBridge.Outlook.Tests
{
    public sealed class OutlookAppointmentWriterTests
    {
        private static readonly DateTime Start = new DateTime(2026, 12, 5, 9, 0, 0, DateTimeKind.Utc);
        private static readonly byte[] RichText = Encoding.ASCII.GetBytes(@"{\rtf1\ansi \b text \b0 {\pict\pngblip 00}}");
        private static readonly IReadOnlyDictionary<long, IReadOnlyList<AttachmentContent>> NoExceptionFiles =
            new Dictionary<long, IReadOnlyList<AttachmentContent>>();

        [Fact]
        public void Create_WritesRichBodyAndCidBeforeFinalStamp_WithoutMeetingStatus()
        {
            var item = new Appointment { Body = "text" }; // The fixture does not decode RTF into Outlook's Body property.
            var source = new SourceItem("source", "Synthetic event", "Room", "text", Start, Start.AddHours(1),
                rtfCompressed: MapiRtf.FromRtf(RichText));
            byte[] bytes = { 2, 4, 6 };
            OutlookAppointmentWriter.Create(new Namespace(item), new Folder(item), source,
                new[] { new AttachmentContent("image.png", bytes, "image-1", 5) }, Start.Date, NoExceptionFiles);

            Assert.Equal(0, item.MeetingStatus);
            Assert.False(item.ReminderSet);
            Assert.Equal(Start, item.StartUTC);
            Assert.Equal(new[] { BridgeCopy.IncompleteStamp, BridgeCopy.IncompleteStamp, BridgeCopy.IncompleteStamp, source.ContentHash }, item.Stamps);
            Assert.Equal(new[] { 0, 0, 1, 1 }, item.SavedAttachmentCounts);
            Assert.Equal(source.SourceId, item.PropertyAccessor.GetProperty(OutlookProperties.SourceId));
            Assert.Equal(RichText, item.RTFBody);
            Assert.Equal(bytes, item.Attachments.Bytes);
            Assert.Equal(6, Assert.IsType<int>(item.Attachments.Position));
            Assert.Equal("image-1", item.Attachments.Last!.GetProperty(OutlookProperties.ContentId));
            Assert.False(File.Exists(item.Attachments.PathAtAdd));
            Assert.False(item.Deleted);
        }

        [Fact]
        public void Create_SameAttachmentCountButDifferentBytes_NeverStampsAsComplete()
        {
            var item = new Appointment();
            item.Attachments.LoseBytesOnSave = true;
            var source = new SourceItem("source", "Synthetic", null, "text", Start, Start.AddHours(1));
            var files = new[] { new AttachmentContent("sample.txt", new byte[] { 1, 2, 3 }) };
            InvalidOperationException error = Assert.Throws<InvalidOperationException>(() => OutlookAppointmentWriter.Create(
                new Namespace(item), new Folder(item), source, files, Start.Date, NoExceptionFiles));
            Assert.Contains("0 вложений из 1", error.Message);
            Assert.All(item.Stamps, stamp => Assert.Equal(BridgeCopy.IncompleteStamp, stamp));
            Assert.True(item.Deleted);
        }

        [Fact]
        public void Create_RefusesToConvertAnInlineOleObjectIntoAnOrdinaryFile()
        {
            var item = new Appointment();
            var source = new SourceItem("source", "Synthetic", null, "", Start, Start.AddHours(1));
            var files = new[] { new AttachmentContent("original.bin", new byte[] { 1, 2, 3 }, renderingPosition: 0, isEmbeddedObject: true) };
            Assert.Throws<NotSupportedException>(() => OutlookAppointmentWriter.Create(
                new Namespace(item), new Folder(item), source, files, Start.Date, NoExceptionFiles));
            Assert.Equal(BridgeCopy.IncompleteStamp, Assert.Single(item.Stamps));
            Assert.True(item.Deleted);
        }

        [Fact]
        public void Create_FailureOfRichBody_NeverStampsAsComplete()
        {
            var item = new Appointment();
            var source = new SourceItem("source", "Synthetic", null, "<p>HTML only</p>", Start, Start.AddHours(1), bodyIsHtml: true);
            Assert.Throws<NotSupportedException>(() => OutlookAppointmentWriter.Create(new Namespace(item), new Folder(item), source,
                Array.Empty<AttachmentContent>(), Start.Date, NoExceptionFiles));
            Assert.Equal(BridgeCopy.IncompleteStamp, Assert.Single(item.Stamps));
            Assert.True(item.Deleted);
        }

        [Fact]
        public void Create_SavesChangedAndDeletedOccurrencesBeforeCompletingSeries()
        {
            DateTime localStart = TimeZoneInfo.ConvertTimeFromUtc(Start, TimeZoneInfo.Local);
            var item = new Appointment();
            var removed = new Appointment();
            var changed = new Appointment();
            DateTime second = Start.AddDays(1), third = Start.AddDays(2);
            item.Pattern.ByOriginalStart[TimeZoneInfo.ConvertTimeFromUtc(second, TimeZoneInfo.Local)] = removed;
            item.Pattern.ByOriginalStart[TimeZoneInfo.ConvertTimeFromUtc(third, TimeZoneInfo.Local)] = changed;
            var rule = new RecurrenceRule(RecurrencePattern.Daily, 1, localStart.Date, occurrences: 4);
            var exceptions = new[]
            {
                new SourceException(second, true),
                new SourceException(third, false, third.AddHours(1), third.AddHours(2), "Moved", body: "New text"),
            };
            var source = new SourceItem("source", "Series", null, "Original text", Start, Start.AddHours(1),
                recurrence: rule, seriesEndUtc: Start.AddDays(3).AddHours(1), exceptions: exceptions);

            OutlookAppointmentWriter.Create(new Namespace(item), new Folder(item), source,
                Array.Empty<AttachmentContent>(), Start.AddDays(-1), NoExceptionFiles);

            Assert.Equal(4, item.Pattern.Occurrences);
            Assert.Equal(localStart.Date, item.Pattern.PatternStartDate);
            Assert.True(removed.Deleted);
            Assert.Equal(third.AddHours(1), changed.StartUTC);
            Assert.Equal("Moved", changed.Subject);
            Assert.Equal("New text", changed.Body);
            Assert.Single(changed.Stamps);
            Assert.Equal(source.ContentHash, item.Stamps[item.Stamps.Count - 1]);
        }

        [Fact]
        public void AllDayOccurrence_CanUseActualRuleTimeButNeverAnAdjacentDay()
        {
            var original = new DateTime(2026, 11, 4);
            var pattern = new Pattern { StartTime = original.AddHours(1) };
            var actual = new Appointment { AllDayEvent = true, Start = original };
            pattern.ByOriginalStart[original.AddHours(1)] = actual;

            Assert.Same(actual, OutlookAppointmentWriter.OpenOriginalOccurrence(pattern, original, allDay: true));
            actual.Start = original.AddDays(1);
            Assert.Throws<InvalidOperationException>(() => OutlookAppointmentWriter.OpenOriginalOccurrence(pattern, original, allDay: true));
            Assert.Throws<COMException>(() => OutlookAppointmentWriter.OpenOriginalOccurrence(pattern, original, allDay: false));
        }

        [Theory]
        [InlineData(@"{\rtf1 \objattph  x}", 1)]
        [InlineData(@"{\rtf1 \\objattph is text}", 0)]
        [InlineData(@"{\rtf1 \bin9 \objattph\objattph}", 1)]
        public void RtfSlotScanner_OnlyCountsRealControlWords(string rtf, int expected)
        {
            Assert.Equal(expected, OutlookInlinePictures.FindPlaceholders(Encoding.ASCII.GetBytes(rtf), 4).Count);
        }

        [Fact]
        public void PositionedInlineCid_BecomesAPicture_AndUnmatchedReferenceIsNotAttachedAsAFile()
        {
            byte[] png = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAACAAAAAgCAIAAAD8GO2jAAAAK0lEQVR4nGN4qOFCU8QwasGoBaMWjFowasGoBaMWjFowasGoBaMWaAwRCwCZgTRMSjM8sgAAAABJRU5ErkJggg==");
            var image = new AttachmentContent("inline.png", png, "photo@example.test", renderingPosition: 6, isInlinePicture: true);
            var ordinary = new AttachmentContent("ordinary.png", png);
            byte[] doc = Encoding.ASCII.GetBytes(@"{\rtf1 before\objattph after}");
            (byte[]? rtf, IReadOnlyList<AttachmentContent> remaining) = OutlookInlinePictures.Restore(doc, new[] { image, ordinary }, Path.GetTempPath());
            Assert.Same(ordinary, Assert.Single(remaining));
            string rendered = Encoding.ASCII.GetString(rtf!);
            Assert.Contains(@"before{\pict\pngblip", rendered);
            Assert.EndsWith("}after}", rendered, StringComparison.Ordinal);
            Assert.Throws<NotSupportedException>(() => OutlookInlinePictures.Restore(Encoding.ASCII.GetBytes(@"{\rtf1 no slot}"),
                new[] { image }, Path.GetTempPath()));
        }

        [Fact]
        public void PlainTextWithAngleBrackets_IsNotTreatedAsHtml()
        {
            const string text = "<b> is a tag";
            var item = new Appointment();
            var source = new SourceItem("source", "Synthetic", null, text, Start, Start.AddHours(1));
            OutlookAppointmentWriter.Create(new Namespace(item), new Folder(item), source,
                Array.Empty<AttachmentContent>(), Start.Date, NoExceptionFiles);
            Assert.Equal(text, item.Body);
            Assert.Equal(source.ContentHash, item.Stamps[item.Stamps.Count - 1]);
        }

        [Theory]
        [InlineData("source", "hash", 0, true)]
        [InlineData(null, "hash", 0, false)]
        [InlineData("source", "changed", 0, false)]
        [InlineData("source", "hash", 1, false)]
        public void OnlyTheReviewedMarkedAppointmentCanBeReplaced(string? id, string hash, int meetingStatus, bool expected)
        {
            var planned = new BridgeCopy("id", "source", ItemKind.Single, Start, Start.AddHours(1), "hash");
            Assert.Equal(expected, OutlookCopyTarget.MatchesCopy(planned, id, hash, meetingStatus));
        }

        [Theory]
        [InlineData("..\\escaped.txt")]
        [InlineData("x.txt:stream")]
        [InlineData("nul.txt")]
        [InlineData("LPT1.log")]
        public void RejectsAnAttachmentNameThatEscapesStaging(string name)
        {
            Assert.Throws<InvalidOperationException>(() => OutlookAppointmentWriter.StagingPath(Path.GetTempPath(), 0, name));
        }

        // Публичные тестовые объекты видны позднему связывателю, но не обращаются к COM или Outlook.
        public sealed class Namespace
        {
            private readonly Appointment _item;
            public Namespace(Appointment item) => _item = item;
            public Appointment GetItemFromID(string id, string store)
            {
                Assert.Equal(_item.EntryID, id);
                Assert.Equal("store", store);
                return _item;
            }
        }

        public sealed class Folder
        {
            public Folder(Appointment item) => Items = new CalendarItems(item);
            public string StoreID => "store";
            public CalendarItems Items { get; }
        }

        public sealed class CalendarItems
        {
            private readonly Appointment _item;
            public CalendarItems(Appointment item) => _item = item;
            public Appointment Add(int type) { Assert.Equal(1, type); return _item; }
        }

        public class LegacyAppointment
        {
            public string? Body { get; set; }
            public Properties PropertyAccessor { get; } = new Properties();
        }

        public sealed class Appointment : LegacyAppointment
        {
            public string EntryID => "id";
            public int MeetingStatus { get; set; } = -1;
            public bool ReminderSet { get; set; } = true;
            public string? Subject { get; set; }
            public string? Location { get; set; }
            public string? Categories { get; set; }
            public int BusyStatus { get; set; }
            public int Sensitivity { get; set; }
            public bool AllDayEvent { get; set; }
            public DateTime Start { get; set; }
            public DateTime End { get; set; }
            public DateTime StartUTC { get; set; }
            public DateTime EndUTC { get; set; }
            public byte[]? RTFBody { get; set; }
            public Files Attachments { get; } = new Files();
            public List<string?> Stamps { get; } = new List<string?>();
            public List<int> SavedAttachmentCounts { get; } = new List<int>();
            public bool Deleted { get; private set; }
            public Pattern Pattern { get; } = new Pattern();

            public void Save()
            {
                Attachments.CheckStaging();
                SavedAttachmentCounts.Add(Attachments.Count);
                Stamps.Add(OutlookProperties.ReadOptional(this, OutlookProperties.ContentHash) as string);
            }

            public Pattern GetRecurrencePattern() => Pattern;

            public void Delete() => Deleted = true;
        }

        public sealed class Pattern
        {
            public int RecurrenceType { get; set; }
            public int Interval { get; set; }
            public DateTime PatternStartDate { get; set; }
            public DateTime StartTime { get; set; }
            public int Duration { get; set; }
            public int Occurrences { get; set; }
            public Dictionary<DateTime, Appointment> ByOriginalStart { get; } = new Dictionary<DateTime, Appointment>();
            public Appointment GetOccurrence(DateTime original) => ByOriginalStart.TryGetValue(original, out Appointment result)
                ? result : throw new COMException("Synthetic Outlook lookup miss", unchecked((int)0x80004005));
        }

        public sealed class Files
        {
            private bool _pending;
            private Attachment? _attachment;
            public int Count => _attachment != null ? 1 : 0;
            public string? PathAtAdd { get; private set; }
            public byte[]? Bytes { get; private set; }
            public object? Position { get; private set; }
            public Properties? Last => _attachment?.PropertyAccessor;
            public bool LoseBytesOnSave { get; set; }

            public Attachment Item(int index) => _attachment!;
            public void Remove(int index) => _attachment = null;

            public Attachment Add(string path, int type, object position, string name)
            {
                Assert.Equal(name, Path.GetFileName(path));
                Assert.Equal(1, type);
                _attachment = new Attachment { FileName = name };
                PathAtAdd = path;
                Position = position;
                _pending = true;
                return _attachment;
            }

            public void CheckStaging()
            {
                if (_pending)
                {
                    Bytes = File.ReadAllBytes(PathAtAdd!);
                    _attachment!.Bytes = LoseBytesOnSave ? new byte[Bytes.Length] : Bytes;
                    _pending = false;
                }
            }
        }

        public sealed class Attachment
        {
            public int Type => 1;
            public string FileName { get; set; } = string.Empty;
            public byte[] Bytes { get; set; } = Array.Empty<byte>();
            public Properties PropertyAccessor { get; } = new Properties();

            public void SaveAsFile(string path) => File.WriteAllBytes(path, Bytes);
        }

        public sealed class Properties
        {
            private readonly Dictionary<string, object> _values = new Dictionary<string, object>();
            public object GetProperty(string property) => _values.TryGetValue(property, out object value) ? value
                : throw new COMException("synthetic missing property", unchecked((int)0x8004010F));
            public void SetProperty(string property, object value) => _values[property] = value;
        }
    }
}
