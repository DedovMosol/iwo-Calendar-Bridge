using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using IwoBridge.Core.Sync;
using Xunit;

namespace IwoBridge.Outlook.Tests
{
    /// <summary>Opt-in COM round trip. Only a local PST with a unique path is opened; neither Exchange nor existing folders are written.</summary>
    public sealed class LiveOutlookLocalStoreTests
    {
        [LocalPstFact]
        public async Task LocalPst_Replace_ReopensTheSameItemForPlainEdits_AndPreservesFileBytes()
        {
            string directory = Path.Combine(Path.GetTempPath(), "iwo-bridge-pst-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            string path = Path.Combine(directory, "replace.pst");
            using var session = new OutlookSession();
            CancellationToken ct = CancellationToken.None;
            try
            {
                var pair = await session.RunWriteAsync(ns => CreateFolders((object)ns, path), ct);
                var target = (OutlookCopyTarget)session.OpenTarget(pair[1], session.Open(pair[0]));
                DateTime start = new DateTime(2027, 3, 10, 14, 0, 0, DateTimeKind.Utc);
                var noOccurrences = new Dictionary<long, IReadOnlyList<AttachmentContent>>();
                // A positioned file exercises the Outlook behavior that can disappear on a subsequent Body assignment.
                var file = new AttachmentContent("data.txt", new byte[] { 2, 3, 5, 7 }, renderingPosition: 4);
                var before = new SourceItem("live-replace", "Before", null, "Before", start, start.AddHours(1));
                var after = new SourceItem("live-replace", "After", null, "Text <b>", start, start.AddHours(1),
                    attachments: new[] { new SyncAttachment(file.Name, file.Content.LongLength) });
                await target.CreateAsync(before, Array.Empty<AttachmentContent>(), start.AddDays(-1), noOccurrences, ct);
                var original = Assert.Single(await target.ReadCopiesAsync(ct));
                var sameElement = new SourceItem("live-replace", "Plain edit", null, "Before", start, start.AddHours(1));
                Assert.True(await target.TryUpdatePlainInPlaceAsync(original.ItemId, sameElement, ct));
                var edited = Assert.Single(await target.ReadCopiesAsync(ct));
                Assert.Equal(original.ItemId, edited.ItemId);
                Assert.Equal(sameElement.ContentHash, edited.ContentHash);
                await target.UpdateAsync(edited.ItemId, after, new[] { file }, start.AddDays(-1), noOccurrences, ct);
                var updated = Assert.Single(await target.ReadCopiesAsync(ct));
                Assert.Equal(after.ContentHash, updated.ContentHash);
                Assert.NotEqual(original.ItemId, updated.ItemId);
                await session.RunAsync(ns =>
                {
                    dynamic item = ns.GetItemFromID(updated.ItemId, pair[1].StoreId);
                    dynamic? attachments = null, saved = null;
                    try
                    {
                        Assert.Contains("Text <b>", (string)item.Body);
                        attachments = item.Attachments;
                        Assert.Equal(1, (int)attachments.Count);
                        saved = attachments.Item(1);
                        string output = Path.Combine(directory, "data.txt");
                        saved.SaveAsFile(output);
                        Assert.Equal(file.Content, File.ReadAllBytes(output));
                    }
                    finally { Com.Release(saved); Com.Release(attachments); Com.Release(item); }
                    return true;
                }, ct);
            }
            finally
            {
                await session.RunWriteAsync(ns => RemoveStore((object)ns, path), ct);
                OutlookSource.DeleteQuietly(directory);
            }
        }

        [LocalPstFact]
        public async Task LocalPst_RichTextSave_KeepsPositionedAndRegularFiles()
        {
            string directory = Path.Combine(Path.GetTempPath(), "iwo-bridge-pst-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            string path = Path.Combine(directory, "rich-files.pst");
            using var session = new OutlookSession();
            CancellationToken ct = CancellationToken.None;
            try
            {
                var pair = await session.RunWriteAsync(ns => CreateFolders((object)ns, path), ct);
                var target = session.OpenTarget(pair[1], session.Open(pair[0]));
                DateTime start = new DateTime(2027, 3, 10, 14, 0, 0, DateTimeKind.Utc);
                const string text = "Synthetic bold text";
                byte[] rtf = MapiRtf.FromRtf(Encoding.ASCII.GetBytes(@"{\rtf1\ansi\deff0{\fonttbl{\f0 Arial;}}\f0 \b Synthetic bold text\b0\par}"));
                var files = new[]
                {
                    new AttachmentContent("повестка.pdf", new byte[] { 1, 3, 5 }, renderingPosition: 4),
                    new AttachmentContent("доклад.msg", new byte[] { 9, 8, 7, 6, 5 }, renderingPosition: 5),
                    new AttachmentContent("regular.txt", new byte[] { 2, 4, 6, 8 }),
                };
                var item = new SourceItem("live-rich-files", "Synthetic rich event", null, text, start, start.AddHours(1),
                    attachments: files.Select(f => new SyncAttachment(f.Name, f.Content.LongLength)), rtfCompressed: rtf);
                await target.CreateAsync(item, files, start.AddDays(-1), new Dictionary<long, IReadOnlyList<AttachmentContent>>(), ct);
                BridgeCopy copy = Assert.Single(await target.ReadCopiesAsync(ct));
                Assert.Equal(item.ContentHash, copy.ContentHash);
                await session.RunAsync(ns =>
                {
                    dynamic saved = ns.GetItemFromID(copy.ItemId, pair[1].StoreId);
                    dynamic? attachments = null;
                    try
                    {
                        Assert.Contains(text, (string)saved.Body);
                        attachments = saved.Attachments;
                        Assert.Equal(files.Length, (int)attachments.Count);
                        for (int i = 1; i <= (int)attachments.Count; i++)
                        {
                            dynamic attachment = attachments.Item(i);
                            try
                            {
                                string name = (string)attachment.FileName;
                                AttachmentContent expected = Assert.Single(files, f => f.Name == name);
                                string filePath = Path.Combine(directory, expected.Name);
                                attachment.SaveAsFile(filePath);
                                Assert.Equal(expected.Content, File.ReadAllBytes(filePath));
                            }
                            finally { Com.Release(attachment); }
                        }
                    }
                    finally { Com.Release(attachments); Com.Release(saved); }
                    return true;
                }, ct);
            }
            finally
            {
                await session.RunWriteAsync(ns => RemoveStore((object)ns, path), ct);
                OutlookSource.DeleteQuietly(directory);
            }
        }

        [LocalPstFact]
        public async Task LocalPst_RoundTrip_RichText_Picture_Attachment_AndSeriesExceptions()
        {
            string directory = Path.Combine(Path.GetTempPath(), "iwo-bridge-pst-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            string path = Path.Combine(directory, "roundtrip.pst");
            using var session = new OutlookSession();
            CancellationToken ct = CancellationToken.None;
            OutlookCalendarRef[]? pair = null;
            try
            {
                pair = await session.RunWriteAsync(ns => CreateFolders((object)ns, path), ct);
                var target = session.OpenTarget(pair[1], session.Open(pair[0]));
                DateTime first = new DateTime(2027, 3, 10, 14, 0, 0, DateTimeKind.Utc);
                const string text = "Synthetic bold text";
                // PNG с проверенной CRC, в теле RTF; отдельный обычный файл проверяем по байтам.
                byte[] pixel = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAACAAAAAgCAIAAAD8GO2jAAAAK0lEQVR4nGN4qOFCU8QwasGoBaMWjFowasGoBaMWjFowasGoBaMWaAwRCwCZgTRMSjM8sgAAAABJRU5ErkJggg==");
                string hex = BitConverter.ToString(pixel).Replace("-", string.Empty);
                string document = @"{\rtf1\ansi\deff0{\fonttbl{\f0 Arial;}}\f0 \b Synthetic bold text\b0\par {\pict\pngblip\picw32\pich32\picwgoal480\pichgoal480 " + hex + "}}";
                byte[] rtf = MapiRtf.FromRtf(Encoding.ASCII.GetBytes(document));
                var file = new AttachmentContent("sample.txt", new byte[] { 65, 66, 67 });
                var localStart = TimeZoneInfo.ConvertTimeFromUtc(first, TimeZoneInfo.Local);
                var rule = new RecurrenceRule(RecurrencePattern.Daily, 1, localStart.Date, occurrences: 5);
                var removed = new SourceException(first.AddDays(1), true);
                var changed = new SourceException(first.AddDays(2), false, first.AddDays(2).AddHours(2), first.AddDays(2).AddHours(3),
                    "Synthetic moved", body: "Exception text"); // This case inherits the series files; explicit clearing is tested separately.
                var item = new SourceItem("synthetic-live", "Synthetic series", "Room", text, first, first.AddHours(1), recurrence: rule,
                    seriesEndUtc: first.AddDays(4).AddHours(1), exceptions: new[] { removed, changed }, rtfCompressed: rtf,
                    attachments: new[] { new SyncAttachment(file.Name, file.Content.Length) });
                await target.CreateAsync(item, new[] { file }, first.AddDays(-1), new Dictionary<long, IReadOnlyList<AttachmentContent>>(), ct);
                BridgeCopy copy = Assert.Single(await target.ReadCopiesAsync(ct));
                Assert.Equal(item.ContentHash, copy.ContentHash);
                Assert.True(copy.CanDeleteWhenMissing);
                Assert.Equal(first.AddDays(4).AddHours(1), copy.SpanEndUtc);
                await session.RunAsync(ns =>
                {
                    Verify((object)ns, pair[1], copy.ItemId, text, file, changed.StartUtc!.Value, directory);
                    return true;
                }, ct);
            }
            finally
            {
                await session.RunWriteAsync(ns => RemoveStore((object)ns, path), CancellationToken.None);
                OutlookSource.DeleteQuietly(directory);
            }
        }

        [LocalPstFact]
        public async Task LocalPst_RemovingInheritedFiles_VerifiesEmptyOrKeepsOldSeries()
        {
            string directory = Path.Combine(Path.GetTempPath(), "iwo-bridge-pst-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            string path = Path.Combine(directory, "clear-files.pst");
            using var session = new OutlookSession();
            CancellationToken ct = CancellationToken.None;
            try
            {
                var pair = await session.RunWriteAsync(ns => CreateFolders((object)ns, path), ct);
                var target = session.OpenTarget(pair[1], session.Open(pair[0]));
                DateTime first = new DateTime(2027, 3, 10, 14, 0, 0, DateTimeKind.Utc);
                DateTime day = TimeZoneInfo.ConvertTimeFromUtc(first, TimeZoneInfo.Local).Date;
                var rule = new RecurrenceRule(RecurrencePattern.Daily, 1, day, occurrences: 4);
                var files = new[] { new AttachmentContent("series.txt", new byte[] { 1, 2, 3 }) };
                var noOccurrenceFiles = new Dictionary<long, IReadOnlyList<AttachmentContent>>();
                var before = new SourceItem("live-clear", "Synthetic series", null, "Series body", first, first.AddHours(1), recurrence: rule);
                await target.CreateAsync(before, files, first.AddDays(-1), noOccurrenceFiles, ct);
                BridgeCopy original = Assert.Single(await target.ReadCopiesAsync(ct));
                DateTime second = first.AddDays(1);
                var change = new SourceException(second, false, second.AddHours(2), second.AddHours(3), "Synthetic exception",
                    body: "No inherited files", attachments: Array.Empty<SyncAttachment>());
                var after = new SourceItem("live-clear", "Synthetic series", null, "Series body", first, first.AddHours(1),
                    recurrence: rule, exceptions: new[] { change });
                try
                {
                    await target.UpdateAsync(original.ItemId, after, files, first.AddDays(-1), noOccurrenceFiles, ct);
                    BridgeCopy stored = Assert.Single(await target.ReadCopiesAsync(ct));
                    Assert.Equal(after.ContentHash, stored.ContentHash); // The writer reopened the exception and verified zero files.
                }
                catch (InvalidOperationException ex) when (ex.Message.Contains("Outlook оставил на повторении вложения серии"))
                {
                    // Outlook 2013 can silently inherit the series files even after Remove + Save on the exception.
                    BridgeCopy stored = Assert.Single(await target.ReadCopiesAsync(ct));
                    Assert.Equal(original.ItemId, stored.ItemId);
                    Assert.Equal(before.ContentHash, stored.ContentHash);
                }
            }
            finally
            {
                await session.RunWriteAsync(ns => RemoveStore((object)ns, path), ct);
                OutlookSource.DeleteQuietly(directory);
            }
        }

        [LocalPstFact]
        public async Task LocalPst_NativeOlePicture_RestoresThePictureInTheText()
        {
            string directory = Path.Combine(Path.GetTempPath(), "iwo-bridge-pst-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            string pst = Path.Combine(directory, "native-picture.pst"), png = Path.Combine(directory, "source.png");
            File.WriteAllBytes(png, Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAACAAAAAgCAIAAAD8GO2jAAAAK0lEQVR4nGN4qOFCU8QwasGoBaMWjFowasGoBaMWjFowasGoBaMWaAwRCwCZgTRMSjM8sgAAAABJRU5ErkJggg=="));
            DateTime start = new DateTime(2027, 8, 10, 9, 0, 0, DateTimeKind.Utc);
            using var session = new OutlookSession();
            CancellationToken ct = CancellationToken.None;
            try
            {
                var pair = await session.RunWriteAsync(ns => CreateFolders((object)ns, pst), ct);
                await session.RunWriteAsync(ns =>
                {
                    SeedNativePicture((object)ns, pair[0], start, png);
                    return true;
                }, ct);
                var source = session.Open(pair[0]);
                SourceRead read = await source.ReadAsync(start.AddDays(-1), start.AddDays(1), Array.Empty<string>(), null, ct);
                Assert.True(read.IsComplete, read.IncompleteReason);
                SourceItem original = Assert.Single(read.Items);
                Assert.True(MapiRtf.TryGetDocument(original.RtfCompressed!, out byte[] raw) && MapiRtf.HasAttachmentPlaceholder(raw));
                var files = await source.LoadAttachmentsAsync(original, ct);
                AttachmentContent image = Assert.Single(files);
                Assert.True(image.IsEmbeddedObject);
                Assert.NotNull(image.RenderingPosition);
                var target = session.OpenTarget(pair[1], source);
                await target.CreateAsync(original, files, start.AddDays(-1), new Dictionary<long, IReadOnlyList<AttachmentContent>>(), ct);
                var copy = Assert.Single(await target.ReadCopiesAsync(ct));
                await session.RunAsync(ns =>
                {
                    dynamic item = ns.GetItemFromID(copy.ItemId, pair[1].StoreId);
                    dynamic? attachments = null, picture = null;
                    try
                    {
                        Assert.Contains("Before", (string)item.Body);
                        Assert.Contains("after", (string)item.Body);
                        Assert.True(HasSavedInlineObject((object)item));
                        attachments = item.Attachments;
                        Assert.Equal(1, (int)attachments.Count);
                        picture = attachments.Item(1);
                        Assert.Equal(6, (int)picture.Type); // Outlook persisted a real visual object, not a .bin file.
                        Assert.Equal(image.RenderingPosition.Value + 1, (int)picture.Position);
                    }
                    finally { Com.Release(picture); Com.Release(attachments); Com.Release(item); }
                    return true;
                }, ct);
            }
            finally
            {
                await session.RunWriteAsync(ns => RemoveStore((object)ns, pst), ct);
                OutlookSource.DeleteQuietly(directory);
            }
        }

        private static void SeedNativePicture(object ns, OutlookCalendarRef calendar, DateTime start, string png)
        {
            dynamic? folder = null, items = null, item = null, inspector = null, editor = null, range = null, shapes = null, picture = null, edited = null;
            try
            {
                folder = OutlookSession.OpenFolder(ns, calendar);
                items = folder.Items;
                item = items.Add(1);
                item.Subject = "Synthetic inline picture";
                item.StartUTC = start;
                item.EndUTC = start.AddHours(1);
                item.Body = "Before  after";
                item.MeetingStatus = 0;
                item.ReminderSet = false;
                item.Save();
                inspector = item.GetInspector;
                inspector.Display(false);
                editor = inspector.WordEditor;
                range = editor.Range(7, 7);
                shapes = editor.InlineShapes;
                picture = shapes.AddPicture(png, false, true, range);
                Com.Release((object)picture); picture = null;
                Com.Release((object)shapes); shapes = null;
                Com.Release((object)range); range = null;
                Com.Release((object)editor); editor = null;
                edited = inspector.CurrentItem;
                edited.Save();
                Com.Release((object)edited); edited = null;
                inspector.Close(0);
                Com.Release((object)inspector); inspector = null;
            }
            finally
            {
                Com.Release((object?)edited);
                Com.Release((object?)picture);
                Com.Release((object?)shapes);
                Com.Release((object?)range);
                Com.Release((object?)editor);
                if (inspector != null)
                {
                    try { inspector.Close(1); }
                    finally { Com.Release((object)inspector); }
                }
                Com.Release((object?)item);
                Com.Release((object?)items);
                Com.Release((object?)folder);
            }
        }

        [LocalPstFact]
        public async Task LocalPst_Series_CleansOnlyMarkedDuplicate_AndDoesNotCreateItAgain()
        {
            string directory = Path.Combine(Path.GetTempPath(), "iwo-bridge-pst-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            string path = Path.Combine(directory, "series-dedupe.pst");
            using var session = new OutlookSession();
            CancellationToken ct = CancellationToken.None;
            try
            {
                var pair = await session.RunWriteAsync(ns => CreateFolders((object)ns, path), ct);
                var target = session.OpenTarget(pair[1], session.Open(pair[0]));
                DateTime day = new DateTime(2027, 8, 10);
                DateTime Utc(DateTime local) => TimeZoneInfo.ConvertTimeToUtc(local, TimeZoneInfo.Local);
                DateTime first = Utc(day), from = Utc(day.AddDays(-1)), to = Utc(day.AddDays(10));
                var rule = new RecurrenceRule(RecurrencePattern.Daily, 1, day, occurrences: 5);
                var timed = new SourceException(Utc(day.AddDays(1)), false, Utc(day.AddDays(1).AddHours(9)), Utc(day.AddDays(1).AddHours(10)),
                    "Moved to a timed slot", isAllDayOverride: false);
                var item = new SourceItem("series-dedupe", "Current series", null, "", first, Utc(day.AddDays(1)),
                    isAllDay: true, recurrence: rule, seriesEndUtc: Utc(day.AddDays(5)), exceptions: new[] { timed });
                var outdated = new SourceItem(item.SourceId, "Older series", null, "", first, Utc(day.AddDays(1)),
                    isAllDay: true, recurrence: rule, seriesEndUtc: Utc(day.AddDays(5)));
                var none = Array.Empty<AttachmentContent>();
                var noExceptions = new Dictionary<long, IReadOnlyList<AttachmentContent>>();
                var source = new SourceSnapshot(new[] { item.ToEvent() }, true);

                Assert.Empty(await target.ReadCopiesAsync(ct));
                await target.CreateAsync(item, none, from, noExceptions, ct);
                await Assert.ThrowsAsync<OutlookCopyConflictException>(() => target.CreateAsync(item, none, from, noExceptions, ct));
                BridgeCopy current = Assert.Single(await target.ReadCopiesAsync(ct));
                Assert.Empty(SyncPlanner.Plan(from, to, source, new[] { current }).Actions);
                await session.RunAsync(ns =>
                {
                    dynamic master = ns.GetItemFromID(current.ItemId, pair[1].StoreId);
                    dynamic? pattern = null, exceptions = null, exception = null, occurrence = null;
                    try
                    {
                        pattern = master.GetRecurrencePattern();
                        exceptions = pattern.Exceptions;
                        Assert.Equal(1, (int)exceptions.Count);
                        exception = exceptions.Item(1);
                        occurrence = exception.AppointmentItem;
                        Assert.False((bool)occurrence.AllDayEvent);
                        Assert.Equal(timed.StartUtc!.Value, (DateTime)occurrence.StartUTC);
                    }
                    finally { Com.Release(occurrence); Com.Release(exception); Com.Release(exceptions); Com.Release(pattern); Com.Release(master); }
                    return true;
                }, ct);

                // Моделируем два клиента, которые записали копии после уже построенного предпросмотра.
                await session.RunWriteAsync(ns =>
                {
                    object folder = OutlookSession.OpenFolder((object)ns, pair[1]);
                    try
                    {
                        OutlookAppointmentWriter.Create((object)ns, folder, outdated, none, from, noExceptions, pair[0].EntryId);
                        OutlookAppointmentWriter.Create((object)ns, folder, outdated, none, from, noExceptions, pair[1].EntryId);
                        dynamic items = ((dynamic)folder).Items;
                        dynamic? own = null;
                        try
                        {
                            own = items.Add(1);
                            own.Subject = item.Subject; // Намеренно совпадающая тема для чужого события без метки.
                            own.StartUTC = first;
                            own.EndUTC = first.AddHours(1);
                            own.ReminderSet = false;
                            own.Save();
                        }
                        finally { Com.Release(own); Com.Release(items); }
                    }
                    finally { Com.Release(folder); }
                    return true;
                }, ct);
                await Assert.ThrowsAsync<OutlookCopyConflictException>(() => target.CreateAsync(item, none, from, noExceptions, ct));
                var both = await target.ReadCopiesAsync(ct);
                Assert.Equal(2, both.Count);
                SyncAction remove = Assert.Single(SyncPlanner.Plan(from, to, source, both).Actions);
                Assert.Equal(SyncReason.DuplicateCopy, remove.Reason);
                Assert.NotEqual(current.ItemId, remove.Copy!.ItemId);
                await target.DeleteAsync(remove.Copy.ItemId, ct);
                var remaining = await target.ReadCopiesAsync(ct);
                Assert.Equal(current.ItemId, Assert.Single(remaining).ItemId);
                Assert.Empty(SyncPlanner.Plan(from, to, source, remaining).Actions);
                Assert.Equal(2, (await target.ReadOwnEventsAsync(from, to, ct)).Count);
            }
            finally
            {
                await session.RunWriteAsync(ns => RemoveStore((object)ns, path), ct);
                OutlookSource.DeleteQuietly(directory);
            }
        }

        [LocalPstFact]
        public async Task LocalPst_DeletedDateOnlyException_RemovesOnlyTheEightOClockOccurrence()
        {
            string directory = Path.Combine(Path.GetTempPath(), "iwo-bridge-pst-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            string path = Path.Combine(directory, "date-only.pst");
            using var session = new OutlookSession();
            CancellationToken ct = CancellationToken.None;
            try
            {
                var pair = await session.RunWriteAsync(ns => CreateFolders((object)ns, path), ct);
                var target = session.OpenTarget(pair[1], session.Open(pair[0]));
                DateTime day = new DateTime(2026, 10, 28); // Wednesday before the copied period.
                DateTime Utc(DateTime local) => TimeZoneInfo.ConvertTimeToUtc(local, TimeZoneInfo.Local);
                DateTime deletedDay = day.AddDays(7), from = Utc(deletedDay.AddDays(-2));
                var recurrence = new RecurrenceRule(RecurrencePattern.Weekly, 1, day, days: WeekDays.Wednesday);
                var source = new SourceItem("removed-at-08", "Synthetic series", null, "", Utc(day.AddHours(8)), Utc(day.AddHours(9)),
                    recurrence: recurrence, exceptions: new[] { new SourceException(Utc(deletedDay), true) });
                await target.CreateAsync(source, Array.Empty<AttachmentContent>(), from, new Dictionary<long, IReadOnlyList<AttachmentContent>>(), ct);
                BridgeCopy copy = Assert.Single(await target.ReadCopiesAsync(ct));
                await session.RunAsync(ns =>
                {
                    dynamic master = ns.GetItemFromID(copy.ItemId, pair[1].StoreId);
                    dynamic? pattern = null, exceptions = null, deleted = null, next = null;
                    try
                    {
                        pattern = master.GetRecurrencePattern();
                        exceptions = pattern.Exceptions;
                        Assert.Equal(1, (int)exceptions.Count);
                        deleted = exceptions.Item(1);
                        Assert.True((bool)deleted.Deleted);
                        Assert.Equal(deletedDay, ((DateTime)deleted.OriginalDate).Date);
                        next = pattern.GetOccurrence(deletedDay.AddDays(7).AddHours(8));
                        Assert.Equal(deletedDay.AddDays(7).AddHours(8), (DateTime)next.Start);
                    }
                    finally { Com.Release(next); Com.Release(deleted); Com.Release(exceptions); Com.Release(pattern); Com.Release(master); }
                    return true;
                }, ct);
            }
            finally
            {
                await session.RunWriteAsync(ns => RemoveStore((object)ns, path), ct);
                OutlookSource.DeleteQuietly(directory);
            }
        }

        [LocalPstFact]
        public async Task LocalPst_EmbeddedMsgFiles_AreCopiedWithTheirNamesAndBytes()
        {
            string directory = Path.Combine(Path.GetTempPath(), "iwo-bridge-pst-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            string pst = Path.Combine(directory, "embedded-messages.pst");
            string data = Path.Combine(directory, "open-data.txt");
            File.WriteAllText(data, "Synthetic standalone file", Encoding.UTF8);
            using var session = new OutlookSession();
            CancellationToken ct = CancellationToken.None;
            DateTime start = new DateTime(2027, 8, 10, 9, 0, 0, DateTimeKind.Utc);
            try
            {
                var pair = await session.RunWriteAsync(ns => CreateFolders((object)ns, pst), ct);
                await session.RunWriteAsync(ns => { SeedEmbeddedMessages((object)ns, pair[0], start, data); return true; }, ct);
                var source = session.Open(pair[0]);
                SourceRead read = await source.ReadAsync(start.AddDays(-1), start.AddDays(1), Array.Empty<string>(), null, ct);
                Assert.True(read.IsComplete, read.IncompleteReason);
                SourceItem item = Assert.Single(read.Items);
                var files = await source.LoadAttachmentsAsync(item, ct);
                Assert.Equal(3, files.Count);
                Assert.Equal(2, files.Count(file => file.Name.EndsWith(".msg", StringComparison.OrdinalIgnoreCase)));
                var target = session.OpenTarget(pair[1], source);
                await target.CreateAsync(item, files, start.AddDays(-1), new Dictionary<long, IReadOnlyList<AttachmentContent>>(), ct);
                BridgeCopy copy = Assert.Single(await target.ReadCopiesAsync(ct));
                await session.RunAsync(ns =>
                {
                    dynamic stored = ns.GetItemFromID(copy.ItemId, pair[1].StoreId);
                    dynamic? attachments = null;
                    try
                    {
                        OutlookSavedAttachments.RequireMatch((object)stored, files, directory);
                        attachments = stored.Attachments;
                        Assert.Equal(3, (int)attachments.Count);
                        for (int i = 1; i <= (int)attachments.Count; i++)
                        {
                            dynamic attachment = attachments.Item(i);
                            try
                            {
                                Assert.Equal(1, (int)attachment.Type);
                                string name = (string)attachment.FileName;
                                AttachmentContent expected = Assert.Single(files, file => file.Name == name);
                                string exported = Path.Combine(directory, "reopened-file-" + i);
                                attachment.SaveAsFile(exported);
                                Assert.Equal(expected.Content, File.ReadAllBytes(exported));
                            }
                            finally { Com.Release((object)attachment); }
                        }
                    }
                    finally { Com.Release((object?)attachments); Com.Release((object)stored); }
                    return true;
                }, ct);
            }
            finally
            {
                await session.RunWriteAsync(ns => RemoveStore((object)ns, pst), ct);
                OutlookSource.DeleteQuietly(directory);
            }
        }

        private static void SeedEmbeddedMessages(object ns, OutlookCalendarRef calendar, DateTime start, string data)
        {
            dynamic? folder = null, root = null, subfolders = null, mailFolder = null, messages = null, items = null, item = null, attachments = null;
            try
            {
                folder = OutlookSession.OpenFolder(ns, calendar);
                root = folder.Parent;
                subfolders = root.Folders;
                mailFolder = subfolders.Add("Synthetic embedded messages", 6);
                messages = mailFolder.Items;
                items = folder.Items;
                item = items.Add(1);
                item.Subject = "Synthetic calendar item with embedded messages";
                item.StartUTC = start;
                item.EndUTC = start.AddHours(1);
                item.Body = "Synthetic text";
                item.ReminderSet = false;
                item.Save();
                attachments = item.Attachments;
                Com.Release((object)attachments.Add(data, 1));
                foreach (string title in new[] { "Вложенный шаблон для проверки", "Второй шаблон (с расширением).msg" })
                {
                    dynamic? mail = null, attachment = null;
                    try
                    {
                        mail = messages.Add(0);
                        mail.Subject = title;
                        mail.Body = "No real mail or recipients: " + title;
                        mail.Save();
                        attachment = attachments.Add(mail, 5);
                        item.Save();
                        Assert.Equal(5, (int)attachment.Type);
                    }
                    finally { Com.Release((object?)attachment); Com.Release((object?)mail); }
                }
            }
            finally
            {
                foreach (object? value in new object?[] { attachments, item, items, messages, mailFolder, subfolders, root, folder })
                {
                    Com.Release(value);
                }
            }
        }

        [LocalPstFact]
        public async Task LocalPst_CidReferencedPicture_IsInsideBody_OrdinaryImageRemainsAFile()
        {
            string directory = Path.Combine(Path.GetTempPath(), "iwo-bridge-pst-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            string pst = Path.Combine(directory, "cid-picture.pst");
            using var session = new OutlookSession();
            CancellationToken ct = CancellationToken.None;
            DateTime start = new DateTime(2027, 8, 10, 9, 0, 0, DateTimeKind.Utc);
            try
            {
                var pair = await session.RunWriteAsync(ns => CreateFolders((object)ns, pst), ct);
                byte[] png = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAACAAAAAgCAIAAAD8GO2jAAAAK0lEQVR4nGN4qOFCU8QwasGoBaMWjFowasGoBaMWjFowasGoBaMWaAwRCwCZgTRMSjM8sgAAAABJRU5ErkJggg==");
                var inline = new AttachmentContent("inline.png", png, "photo@example.test");
                var ordinary = new AttachmentContent("ordinary.png", png);
                byte[] raw = Encoding.ASCII.GetBytes(@"{\rtf1\ansi\fromhtml1{\fonttbl{\f0 Arial;}}\f0 Before {\*\htmltag96 <img src=""cid:photo@example.test"" width=""32"" height=""32"">} after}");
                byte[] rtf = MapiRtf.FromRtf(raw);
                var source = new SourceItem("cid-inline", "Synthetic CID picture event", null, "Before after", start, start.AddHours(1), rtfCompressed: rtf);
                var target = session.OpenTarget(pair[1], session.Open(pair[0]));
                await target.CreateAsync(source, new[] { inline, ordinary }, start.AddDays(-1), new Dictionary<long, IReadOnlyList<AttachmentContent>>(), ct);
                BridgeCopy copy = Assert.Single(await target.ReadCopiesAsync(ct));
                await session.RunAsync(ns =>
                {
                    dynamic item = ns.GetItemFromID(copy.ItemId, pair[1].StoreId);
                    dynamic? attachments = null;
                    try
                    {
                        Assert.Contains("Before", (string)item.Body);
                        Assert.Contains("after", (string)item.Body);
                        Assert.True(HasSavedInlineObject((object)item));
                        attachments = item.Attachments;
                        Assert.Equal(2, (int)attachments.Count); // Native picture object plus exactly one ordinary file.
                        int regularFiles = 0;
                        for (int i = 1; i <= (int)attachments.Count; i++)
                        {
                            dynamic attachment = attachments.Item(i);
                            try
                            {
                                if ((int)attachment.Type != 1) { continue; }
                                regularFiles++;
                                Assert.Equal(ordinary.Name, (string)attachment.FileName);
                                string path = Path.Combine(directory, "copied-png");
                                attachment.SaveAsFile(path);
                                Assert.Equal(png, File.ReadAllBytes(path));
                            }
                            finally { Com.Release((object)attachment); }
                        }
                        Assert.Equal(1, regularFiles);
                    }
                    finally { Com.Release((object?)attachments); Com.Release((object)item); }
                    return true;
                }, ct);
            }
            finally
            {
                await session.RunWriteAsync(ns => RemoveStore((object)ns, pst), CancellationToken.None);
                OutlookSource.DeleteQuietly(directory);
            }
        }

        private static OutlookCalendarRef[] CreateFolders(object ns, string path)
        {
            dynamic session = ns;
            session.AddStoreEx(path, 3); // olStoreUnicode
            dynamic? root = FindRoot(ns, path), folders = null, from = null, to = null;
            try
            {
                if (root == null) { throw new InvalidOperationException("The local test PST was not mounted."); }
                folders = root.Folders;
                from = folders.Add("Synthetic source", 9); // olFolderCalendar
                to = folders.Add("Synthetic target", 9);
                return new[]
                {
                    new OutlookCalendarRef("Synthetic source", (string)from.EntryID, (string)from.StoreID),
                    new OutlookCalendarRef("Synthetic target", (string)to.EntryID, (string)to.StoreID),
                };
            }
            finally { Com.Release(to); Com.Release(from); Com.Release(folders); Com.Release(root); }
        }

        private static object? FindRoot(object ns, string path)
        {
            dynamic stores = ((dynamic)ns).Stores;
            try
            {
                for (int i = 1; i <= (int)stores.Count; i++)
                {
                    dynamic store = stores.Item(i);
                    try
                    {
                        if (string.Equals((string)store.FilePath, path, StringComparison.OrdinalIgnoreCase))
                        {
                            return (object)store.GetRootFolder();
                        }
                    }
                    finally { Com.Release(store); }
                }

                return null;
            }
            finally { Com.Release(stores); }
        }

        private static bool RemoveStore(object ns, string path)
        {
            object? root = FindRoot(ns, path);
            if (root == null) { return false; }
            try { ((dynamic)ns).RemoveStore(root); return true; }
            finally { Com.Release(root); }
        }

        private static bool HasSavedInlineObject(object item)
        {
            dynamic? inspector = null, doc = null, shapes = null;
            try
            {
                inspector = ((dynamic)item).GetInspector;
                doc = inspector.WordEditor;
                shapes = doc.InlineShapes;
                return (int)shapes.Count > 0;
            }
            finally
            {
                Com.Release((object?)shapes);
                Com.Release((object?)doc);
                if (inspector != null)
                {
                    try { inspector.Close(1); }
                    finally { Com.Release((object)inspector); }
                }
            }
        }

        private static void Verify(object ns, OutlookCalendarRef target, string itemId, string text, AttachmentContent expected, DateTime changedStart, string directory)
        {
            dynamic item = ((dynamic)ns).GetItemFromID(itemId, target.StoreId);
            dynamic? attachments = null, file = null, pattern = null, exceptions = null;
            try
            {
                Assert.Contains(text, (string)item.Body);
                byte[]? value = OutlookSource.ReadRtf((object)item);
                Assert.NotNull(value);
                Assert.True(MapiRtf.TryGetDocument(value!, out byte[] raw));
                Assert.True(MapiRtf.HasPicture(raw) || MapiRtf.HasAttachmentPlaceholder(raw));
                Assert.Contains("\\b", Encoding.ASCII.GetString(raw));
                Assert.True(HasSavedInlineObject((object)item));
                attachments = item.Attachments;
                Assert.True((int)attachments.Count >= 1);
                for (int i = 1; i <= (int)attachments.Count; i++)
                {
                    file = attachments.Item(i);
                    if ((int)file.Type == 1 && string.Equals((string)file.FileName, expected.Name, StringComparison.Ordinal)) { break; }
                    Com.Release(file);
                    file = null;
                }

                Assert.NotNull((object?)file);
                string path = Path.Combine(directory, expected.Name);
                file!.SaveAsFile(path);
                Assert.Equal(expected.Content, File.ReadAllBytes(path));
                pattern = item.GetRecurrencePattern();
                exceptions = pattern.Exceptions;
                Assert.Equal(2, (int)exceptions.Count);
                for (int i = 1; i <= 2; i++)
                {
                    dynamic entry = exceptions.Item(i);
                    dynamic? changed = null, fields = null;
                    try
                    {
                        if ((bool)entry.Deleted) { continue; }
                        changed = entry.AppointmentItem;
                        Assert.Equal(changedStart, (DateTime)changed.StartUTC);
                        Assert.Equal("Synthetic moved", (string)changed.Subject);
                        fields = changed.Attachments;
                        Assert.True((int)fields.Count > 0, "The exception without a separate attachment list must inherit the series files.");
                    }
                    finally { Com.Release(fields); Com.Release(changed); Com.Release(entry); }
                }
            }
            finally { Com.Release(exceptions); Com.Release(pattern); Com.Release(file); Com.Release(attachments); Com.Release(item); }
        }
    }

    public sealed class LocalPstFactAttribute : FactAttribute
    {
        public LocalPstFactAttribute()
        {
            if (Environment.GetEnvironmentVariable("IWO_LIVE_OUTLOOK_PST") != "1") { Skip = "Local Outlook PST test is opt-in."; }
        }
    }
}
