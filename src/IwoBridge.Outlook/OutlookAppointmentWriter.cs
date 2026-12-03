using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using IwoBridge.Core.Errors;
using IwoBridge.Core.Sync;
using IwoBridge.Core.Time;
using Microsoft.CSharp.RuntimeBinder;

namespace IwoBridge.Outlook
{
    /// <summary>Новая запись как обычное событие, без участников, напоминаний и отправки приглашений.</summary>
    internal static class OutlookAppointmentWriter
    {
        private const int OlAppointmentItem = 1;
        private const int OlByValue = 1;
        private const int DispMemberNotFound = unchecked((int)0x80020003);
        private const int DispUnknownName = unchecked((int)0x80020006);
        private const int InvalidArgument = unchecked((int)0x80070057);
        private const int OutlookOccurrenceUnavailable = unchecked((int)0x80004005);
        private const int OlSave = 0;
        private const int OlDiscard = 1;

        public static void Create(object ns, object folder, SourceItem source, IReadOnlyList<AttachmentContent> files,
            DateTime windowStartUtc, IReadOnlyDictionary<long, IReadOnlyList<AttachmentContent>> occurrenceFiles, string? sourceFolder = null)
        {
            TimeZoneInfo local = TimeZoneInfo.Local;
            TimeZoneInfo recurrenceZone = source.RecurrenceTimeZoneId is string id ? TimeZoneInfo.FindSystemTimeZoneById(id) : local;
            var windowZone = TargetTimeZone.FromRules(recurrenceZone);
            RecurrenceClip.Write? clip = RecurrenceClip.ForWrite(source, windowStartUtc, windowZone);
            DateTime start = Local(source.StartUtc, recurrenceZone), end = Local(source.EndUtc, recurrenceZone);
            if (clip?.Clipped == true)
            {
                // Сдвигаем местное время, а не UTC: иначе переход на летнее время сдвинул бы всю серию.
                end = clip.StartDate + start.TimeOfDay + (end - start);
                start = clip.StartDate + start.TimeOfDay;
            }

            string storeId = (string)((dynamic)folder).StoreID;
            string? draftId = null;
            string hash = source.ContentHash;
            try
            {
                draftId = WriteMaster(folder, source, files, clip?.Rule, start, end, sourceFolder);
                if (clip != null)
                {
                    foreach (SourceException exception in source.Exceptions)
                    {
                        if (Local(exception.OriginalStartUtc, recurrenceZone).Date < clip.StartDate)
                        {
                            continue;
                        }

                        WriteException(ns, storeId, draftId, source, exception, occurrenceFiles, local);
                        StaWorker.Touch();
                    }
                }
            }
            catch (Exception)
            {
                Discard(ns, storeId, draftId, source.SourceId);
                throw;
            }

            // Если финальный Save не подтвердился, копию не удаляем вслепую. Новый снимок покажет её метку.
            OperationStep.Run("Outlook Save: подтверждение готовой копии", () =>
            {
                dynamic item = ((dynamic)ns).GetItemFromID(draftId, storeId);
                try
                {
                    OutlookProperties.Set((object)item, OutlookProperties.ContentHash, hash);
                    item.Save();
                }
                finally
                {
                    Com.Release(item);
                }

                object saved = ((dynamic)ns).GetItemFromID(draftId, storeId);
                try
                {
                    if (!string.Equals(OutlookProperties.ReadOptional(saved, OutlookProperties.SourceId) as string, source.SourceId, StringComparison.Ordinal)
                        || !string.Equals(OutlookProperties.ReadOptional(saved, OutlookProperties.ContentHash) as string, hash, StringComparison.Ordinal))
                    {
                        throw new InvalidOperationException("Outlook не подтвердил метки новой копии. Прежняя не удалена.");
                    }
                }
                finally
                {
                    Com.Release(saved);
                }
            });
        }

        private static string WriteMaster(object folder, SourceItem source, IReadOnlyList<AttachmentContent> files,
            RecurrenceRule? rule, DateTime start, DateTime end, string? sourceFolder)
        {
            dynamic? items = null, appointment = null, pattern = null;
            try
            {
                items = ((dynamic)folder).Items;
                appointment = items.Add(OlAppointmentItem);
                appointment.MeetingStatus = 0;
                appointment.ReminderSet = false;
                appointment.Subject = source.Subject;
                appointment.Location = source.Location;
                appointment.BusyStatus = (int)source.Busy;
                appointment.Sensitivity = (int)source.Sensitivity;
                appointment.AllDayEvent = source.IsAllDay;
                if (rule != null && source.RecurrenceTimeZoneId is string zoneId)
                {
                    SetSeriesTimes((object)appointment, zoneId, start, end);
                }
                else
                {
                    SetTimes((object)appointment, source.IsAllDay, start, end, source.StartUtc, source.EndUtc, useLocal: rule != null);
                }

                WriteCategories((object)appointment, source.Categories);
                if (rule != null)
                {
                    pattern = appointment.GetRecurrencePattern();
                    OutlookRecurrenceMapper.Apply((object)pattern, rule, start, end);
                    Com.Release(pattern);
                    pattern = null;
                }

                OutlookProperties.Set((object)appointment, OutlookProperties.SourceId, source.SourceId);
                OutlookProperties.Set((object)appointment, OutlookProperties.ContentHash, BridgeCopy.IncompleteStamp);
                if (sourceFolder != null)
                {
                    OutlookProperties.Set((object)appointment, OutlookProperties.SourceFolder, sourceFolder);
                    if (rule != null)
                    {
                        OutlookProperties.Set((object)appointment, OutlookProperties.SeriesEndUtc, source.SpanEndUtc.Ticks.ToString(CultureInfo.InvariantCulture));
                    }
                }
                // У Outlook объект должен быть сохранён до изменения коллекции Attachments.
                appointment.Save();
                string id = (string)appointment.EntryID;
                if (string.IsNullOrEmpty(id))
                {
                    throw new InvalidOperationException("Outlook не вернул идентификатор сохранённой копии.");
                }

                try
                {
                    SaveContent((object)appointment, source.Body, source.BodyIsHtml, source.RtfCompressed, files, replaceAttachments: files.Count > 0);
                }
                catch (Exception)
                {
                    // Это только что созданный черновик, не прежняя копия. Метка «не дописано» переживёт отказ удаления.
                    TryDiscard((object)appointment, source.SourceId);
                    throw;
                }

                return id;
            }
            finally
            {
                Com.Release(pattern);
                Com.Release(appointment);
                Com.Release(items);
            }
        }

        private static void WriteException(object ns, string storeId, string id, SourceItem series, SourceException change,
            IReadOnlyDictionary<long, IReadOnlyList<AttachmentContent>> files, TimeZoneInfo zone)
        {
            DateTime original = Local(change.OriginalStartUtc, zone);
            OperationStep.Run("Outlook: исключение серии от " + original.ToString("dd.MM.yyyy HH:mm", CultureInfo.InvariantCulture), () =>
            {
                // Не держим мастер и RecurrencePattern между правками: Outlook кэширует исключения у открытых объектов.
                dynamic? master = null, pattern = null, occurrence = null;
                try
                {
                    master = ((dynamic)ns).GetItemFromID(id, storeId);
                    pattern = master.GetRecurrencePattern();
                    occurrence = OperationStep.Run<object>("Outlook GetOccurrence: исходное вхождение " + original.ToString("dd.MM.yyyy HH:mm", CultureInfo.InvariantCulture),
                        () => OpenOriginalOccurrence((object)pattern, original, series.IsAllDay,
                            deletedDateOnly: change.IsDeleted && original.TimeOfDay == TimeSpan.Zero));
                    if (change.IsDeleted)
                    {
                        OperationStep.Run("Outlook: удаление исходного вхождения из новой серии", () => { occurrence.Delete(); });
                        return;
                    }

                    DateTime start = change.StartUtc!.Value, end = change.EndUtc!.Value;
                    bool allDay = change.IsAllDayOverride ?? series.IsAllDay;
                    if (change.IsAllDayOverride.HasValue)
                    {
                        occurrence.AllDayEvent = allDay;
                    }

                    SetTimes((object)occurrence, allDay, Local(start, zone), Local(end, zone), start, end, useLocal: false);
                    if (change.Subject != null) { occurrence.Subject = change.Subject; }
                    if (change.Location != null) { occurrence.Location = change.Location; }
                    if (change.IsPrivate) { occurrence.Sensitivity = (int)ItemSensitivity.Private; }
                    if (change.Categories != null) { WriteCategories((object)occurrence, change.Categories); }

                    bool hasFiles = files.TryGetValue(change.OriginalStartUtc.Ticks, out IReadOnlyList<AttachmentContent>? actual);
                    if (change.Attachments.Count != 0 && !hasFiles)
                    {
                        throw new InvalidOperationException("Вложения повторения не прочитаны. Прежняя копия не заменена.");
                    }

                    bool replaceAttachments = hasFiles || change.HasAttachmentSnapshot;
                    if (replaceAttachments)
                    {
                        // После первого Save берём AppointmentItem из Exceptions, а не продолжаем писать в виртуальное вхождение.
                        occurrence.Save();
                        ReopenStoredException();
                    }

                    SaveContent((object)occurrence, change.DescriptionForWrite(series), change.BodyIsHtml, change.RtfCompressed,
                        actual ?? Array.Empty<AttachmentContent>(), replaceAttachments);

                    if (replaceAttachments && !hasFiles && change.RtfCompressed == null)
                    {
                        ReopenStoredException();
                        dynamic stored = occurrence!.Attachments;
                        try
                        {
                            if ((int)stored.Count != 0)
                            {
                                throw new InvalidOperationException("Outlook оставил на повторении вложения серии. Новая серия не подтверждена.");
                            }
                        }
                        finally
                        {
                            Com.Release((object)stored);
                        }
                    }

                    void ReopenStoredException()
                    {
                        Com.Release((object?)occurrence);
                        occurrence = null;
                        Com.Release((object?)pattern);
                        pattern = null;
                        Com.Release((object?)master);
                        master = null;
                        master = ((dynamic)ns).GetItemFromID(id, storeId);
                        pattern = master.GetRecurrencePattern();
                        occurrence = OperationStep.Run<object>("Outlook Exceptions: повторное открытие сохранённого вхождения",
                            () => FindStoredException((object)pattern, original, series.IsAllDay));
                    }
                }
                finally
                {
                    Com.Release(occurrence);
                    Com.Release(pattern);
                    Com.Release(master);
                }
            });
        }

        internal static object OpenOriginalOccurrence(object recurrence, DateTime original, bool allDay, bool deletedDateOnly = false)
        {
            dynamic pattern = recurrence;
            try
            {
                return (object)pattern.GetOccurrence(original);
            }
            catch (COMException ex) when ((allDay || deletedDateOnly) && ex.ErrorCode == OutlookOccurrenceUnavailable)
            {
                // Outlook может вернуть OriginalDate удалённого исключения как 00:00, хотя серия начинается, например, в 08:00.
                // Проверяем только тот же день и время сохранённого правила; соседние и перенесённые вхождения не трогаем.
                DateTime lookup = original.Date + ((DateTime)pattern.StartTime).TimeOfDay;
                if (lookup == original) { throw; }
                dynamic occurrence = pattern.GetOccurrence(lookup);
                bool accepted = false;
                try
                {
                    DateTime actual = (DateTime)occurrence.Start;
                    accepted = (bool)occurrence.AllDayEvent == allDay && (allDay ? actual.Date == original.Date : actual == lookup);
                    return accepted ? (object)occurrence : throw new InvalidOperationException(
                        "Outlook не подтвердил исходный день повторения. Прежняя копия не заменена.", ex);
                }
                finally
                {
                    if (!accepted) { Com.Release((object)occurrence); }
                }
            }
        }

        private static object FindStoredException(object recurrence, DateTime original, bool allDay)
        {
            dynamic exceptions = ((dynamic)recurrence).Exceptions;
            try
            {
                for (int i = 1; i <= (int)exceptions.Count; i++)
                {
                    dynamic exception = exceptions.Item(i);
                    try
                    {
                        DateTime stored = (DateTime)exception.OriginalDate;
                        if (!(bool)exception.Deleted && (allDay ? stored.Date == original.Date : stored.Ticks == original.Ticks))
                        {
                            return (object)exception.AppointmentItem;
                        }
                    }
                    finally
                    {
                        Com.Release((object)exception);
                    }
                }
            }
            finally
            {
                Com.Release((object)exceptions);
            }

            throw new InvalidOperationException("Outlook не вернул сохранённое исключение серии. Прежняя копия не заменена.");
        }

        private static DateTime Local(DateTime utc, TimeZoneInfo zone) =>
            TimeZoneInfo.ConvertTimeFromUtc(TimeMapper.ToUtc(utc), zone);

        private static void SetTimes(object item, bool allDay, DateTime start, DateTime end,
            DateTime startUtc, DateTime endUtc, bool useLocal)
        {
            dynamic appointment = item;
            if (allDay || useLocal)
            {
                appointment.Start = start;
                appointment.End = end;
            }
            else
            {
                appointment.StartUTC = startUtc;
                appointment.EndUTC = endUtc;
            }
        }

        private static void SetSeriesTimes(object item, string zoneId, DateTime start, DateTime end)
        {
            dynamic appointment = item;
            dynamic? application = null, zones = null, zone = null;
            try
            {
                application = appointment.Application;
                zones = application.TimeZones;
                zone = zones.Item(zoneId);
                appointment.StartTimeZone = zone;
                appointment.EndTimeZone = zone;
                appointment.StartInStartTimeZone = start;
                appointment.EndInEndTimeZone = end;
            }
            finally
            {
                Com.Release(zone);
                Com.Release(zones);
                Com.Release(application);
            }
        }

        internal static bool TrySavePlainFields(object item, SourceItem source, string folderId)
        {
            dynamic appointment = item;
            if ((bool)appointment.IsRecurring || !(bool)appointment.Saved)
            {
                return false;
            }

            dynamic attachments = appointment.Attachments;
            try
            {
                if ((int)attachments.Count != 0)
                {
                    return false;
                }
            }
            finally
            {
                Com.Release((object)attachments);
            }

            bool changedBody = !string.Equals((string)appointment.Body, source.Body, StringComparison.Ordinal);
            if (changedBody)
            {
                var existing = OutlookSource.ReadDescription(item);
                if (existing.IsHtml || existing.Rtf != null)
                {
                    return false;
                }
            }

            OperationStep.Run("Outlook Save: правка существующей копии", () =>
            {
                if ((string)appointment.Subject != source.Subject) { appointment.Subject = source.Subject; }
                if ((string)appointment.Location != source.Location) { appointment.Location = source.Location; }
                if ((int)appointment.BusyStatus != (int)source.Busy) { appointment.BusyStatus = (int)source.Busy; }
                if ((int)appointment.Sensitivity != (int)source.Sensitivity) { appointment.Sensitivity = (int)source.Sensitivity; }
                if ((bool)appointment.ReminderSet) { appointment.ReminderSet = false; }
                if ((bool)appointment.AllDayEvent != source.IsAllDay || (DateTime)appointment.StartUTC != source.StartUtc
                    || (DateTime)appointment.EndUTC != source.EndUtc)
                {
                    appointment.AllDayEvent = source.IsAllDay;
                    TimeZoneInfo zone = TimeZoneInfo.Local;
                    SetTimes(item, source.IsAllDay, Local(source.StartUtc, zone), Local(source.EndUtc, zone), source.StartUtc, source.EndUtc, useLocal: false);
                }

                if (changedBody) { appointment.Body = source.Body; }
                if (!EventCategories.Same(OutlookSource.ReadCategories(item), source.Categories))
                {
                    WriteCategories(item, source.Categories);
                }

                OutlookProperties.Set(item, OutlookProperties.SourceFolder, folderId);
                OutlookProperties.Set(item, OutlookProperties.ContentHash, source.ContentHash);
                appointment.Save();
            });
            return true;
        }

        private static void WriteCategories(object item, IReadOnlyList<string> names)
        {
            if (names.Count == 0)
            {
                ((dynamic)item).Categories = string.Empty;
            }
            else
            {
                // Не соединяем названия через запятую: разделитель может быть частью названия.
                OutlookProperties.Set(item, OutlookProperties.Keywords, new List<string>(names).ToArray());
            }
        }

        private static void SaveContent(object item, string? body, bool bodyIsHtml, byte[]? rtf,
            IReadOnlyList<AttachmentContent> files, bool replaceAttachments)
        {
            string? directory = files.Count == 0 && rtf is null ? null
                : Path.Combine(Path.GetTempPath(), "iwo-attach-" + Guid.NewGuid().ToString("N"));
            try
            {
                if (files.Count != 0)
                {
                    (rtf, files) = OperationStep.Run("Outlook: восстановление встроенных изображений", () =>
                        OutlookInlinePictures.Restore(rtf, files, directory!));
                }

                if (replaceAttachments)
                {
                    OperationStep.Run("Outlook Attachments: снятие унаследованных вложений", () => ClearAttachments(item));
                }

                // Перезапись всего текста в WordEditor может удалить позиции файлов из документа. Сначала фиксируем
                // описание, затем добавляем файлы; повторно тело не записываем, а картинки самого документа не чистим.
                OperationStep.Run("Outlook: запись описания и сохранение копии", () => SaveBody(item, body, bodyIsHtml, rtf, directory));

                if (replaceAttachments && files.Count != 0)
                {
                    OperationStep.Run("Outlook Attachments: запись файлов после описания", () =>
                    {
                        IReadOnlyList<PendingMsg> pending = WriteAttachments(item, files, directory!);
                        ((dynamic)item).Save();
                        if (pending.Count != 0)
                        {
                            CompleteMsgAttachments(item, pending);
                            // При сохранении меняем свойство самой встречи вместе с потоками вложений.
                            // Метку черновика не снимаем до проверки всех байтов.
                            OutlookProperties.Set(item, OutlookProperties.ContentHash, BridgeCopy.IncompleteStamp);
                            ((dynamic)item).Save();
                        }
                    });
                    OperationStep.Run("Outlook Attachments: проверка сохранённых файлов", () => OutlookSavedAttachments.RequireMatch(item, files, directory!));
                }
            }
            finally
            {
                if (directory != null)
                {
                    OutlookSource.DeleteQuietly(directory);
                }
            }
        }

        private static void SaveBody(object item, string? body, bool bodyIsHtml, byte[]? rtf, string? directory)
        {
            dynamic appointment = item;
            if (rtf is null)
            {
                if (bodyIsHtml && !string.IsNullOrWhiteSpace(body))
                {
                    throw new NotSupportedException("Описание доступно только в HTML. Перенос без оформления отключён; прежняя копия не заменена.");
                }

                if (body != null)
                {
                    appointment.Body = body;
                }

                appointment.Save();
                return;
            }

            if (!MapiRtf.TryGetDocument(rtf, out byte[] document))
            {
                throw new InvalidOperationException("Не удалось распаковать RTF описания. Прежняя копия не заменена.");
            }

            bool direct = true;
            try
            {
                appointment.RTFBody = document;
            }
            catch (Exception ex) when (ex is RuntimeBinderException || ex.HResult == InvalidArgument
                || ex.HResult == DispUnknownName || ex.HResult == DispMemberNotFound)
            {
                // Outlook 2007 не имеет RTFBody, а Outlook 2013 может отклонить даже собственный Byte[].
                direct = false;
            }

            bool needsPicture = MapiRtf.HasPicture(document);
            int importedObjects = 0;
            if (direct)
            {
                appointment.Save();
            }
            else
            {
                importedObjects = SaveWithWordEditor(item, document, directory!, needsPicture);
            }

            byte[]? saved = OutlookSource.ReadRtf(item);
            if (saved is null || !MapiRtf.TryGetDocument(saved, out byte[] actual))
            {
                throw new InvalidOperationException("Outlook не подтвердил сохранение RTF. Прежняя копия не заменена.");
            }

            string text = bodyIsHtml ? EventBody.ToPlainText(body) : body ?? string.Empty;
            if (!string.IsNullOrWhiteSpace(text) && string.IsNullOrWhiteSpace((string)appointment.Body))
            {
                throw new InvalidOperationException("Outlook не сохранил текст форматированного описания. Прежняя копия не заменена.");
            }

            // Outlook может вынести изображение из RTF в OLE-вложение. \objattph само по себе не считается рисунком:
            // убеждаемся, что после Save редактор действительно видит импортированные визуальные объекты.
            if (needsPicture && !MapiRtf.HasPicture(actual) && (!MapiRtf.HasAttachmentPlaceholder(actual)
                || CountSavedShapes(item) < Math.Max(1, importedObjects)))
            {
                throw new InvalidOperationException("Outlook не подтвердил встроенный рисунок. Прежняя копия не заменена.");
            }
        }

        private static int CountSavedShapes(object item)
        {
            dynamic? inspector = null, document = null;
            try
            {
                inspector = ((dynamic)item).GetInspector;
                document = inspector.WordEditor;
                return CountShapes((object)document);
            }
            finally
            {
                Com.Release((object?)document);
                if (inspector != null)
                {
                    try { inspector.Close(OlDiscard); }
                    catch (COMException) { }
                    finally { Com.Release((object)inspector); }
                }
            }
        }

        private static int CountShapes(object wordDocument)
        {
            dynamic document = wordDocument;
            dynamic? inline = null, floating = null;
            try
            {
                inline = document.InlineShapes;
                floating = document.Shapes;
                return (int)inline.Count + (int)floating.Count;
            }
            finally
            {
                Com.Release((object?)floating);
                Com.Release((object?)inline);
            }
        }

        private static int SaveWithWordEditor(object item, byte[] rtf, string directory, bool needsPicture)
        {
            Directory.CreateDirectory(directory);
            string path = Path.Combine(directory, "body.rtf");
            File.WriteAllBytes(path, rtf);
            dynamic? inspector = null, document = null, range = null, editedItem = null;
            bool committed = false;
            try
            {
                inspector = ((dynamic)item).GetInspector;
                // Outlook 2013 даёт редактировать невидимый WordEditor, но Save не переносит его буфер в событие.
                // Открываем редактор только для этой черновой копии или её повторения, без модального ожидания.
                inspector.Display(false);
                document = inspector.WordEditor;
                range = document.Content;
                range.Text = string.Empty;
                Com.Release(range);
                range = null;
                range = document.Range(0, 0);
                range.InsertFile(path, string.Empty, false, false, false); // Не вставляем ссылку на временный файл.
                int imported = needsPicture ? CountShapes((object)document) : 0;
                if (needsPicture && imported == 0)
                {
                    throw new InvalidOperationException("Редактор Outlook не импортировал встроенный рисунок. Прежняя копия не заменена.");
                }

                Com.Release((object)range);
                range = null;
                Com.Release((object)document);
                document = null;
                editedItem = inspector.CurrentItem;
                editedItem.Save();
                Com.Release((object)editedItem);
                editedItem = null;
                inspector.Close(OlSave);
                committed = true;
                return imported;
            }
            finally
            {
                Com.Release((object?)editedItem);
                Com.Release(range);
                Com.Release(document);
                if (inspector != null)
                {
                    try { if (!committed) { inspector.Close(OlDiscard); } }
                    catch (COMException) { }
                    finally { Com.Release(inspector); }
                }
            }
        }

        private static void ClearAttachments(object item)
        {
            dynamic attachments = ((dynamic)item).Attachments;
            try
            {
                for (int i = (int)attachments.Count; i > 0; i--)
                {
                    attachments.Remove(i);
                }
            }
            finally
            {
                Com.Release((object)attachments);
            }
        }

        private static IReadOnlyList<PendingMsg> WriteAttachments(object item, IReadOnlyList<AttachmentContent> files, string directory)
        {
            List<PendingMsg>? pending = null;
            dynamic attachments = ((dynamic)item).Attachments;
            try
            {
                for (int i = 0; i < files.Count; i++)
                {
                    AttachmentContent file = files[i];
                    string path = StagingPath(directory, i, file.Name);
                    string parent = Path.GetDirectoryName(path)!;
                    bool isMsg = file.Name.EndsWith(".msg", StringComparison.OrdinalIgnoreCase)
                        && file.Content.Length > 16 && OutlookDibPicture.LooksLikeStorage(file.Content);
                    // Attachments.Add распознаёт MSG по сигнатуре и перепаковывает даже olByValue.
                    // Помечаем заголовок временного файла, сохраняя длину, которую Outlook запоминает в PR_ATTACH_SIZE.
                    byte[]? marker = isMsg ? Guid.NewGuid().ToByteArray() : null;
                    Directory.CreateDirectory(parent);
                    using (var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    {
                        int prefix = marker?.Length ?? 0;
                        if (marker != null) { stream.Write(marker, 0, marker.Length); }
                        stream.Write(file.Content, prefix, file.Content.Length - prefix);
                    }

                    // Позиционное MSG Outlook может перепаковать при построении RTF. Храним MSG как видимый файл.
                    // Подтверждённые картинки уже в теле; у обычных файлов с CID не прячем иконку.
                    object position = !isMsg && file.RenderingPosition is int offset ? (object)checked(offset + 1) : Type.Missing;
                    dynamic attachment = attachments.Add(path, OlByValue, position, file.Name);
                    try
                    {
                        if (isMsg)
                        {
                            pending ??= new List<PendingMsg>();
                            pending.Add(new PendingMsg(file, marker!));
                        }

                        if (file.ContentId != null)
                        {
                            OutlookProperties.Set((object)attachment, OutlookProperties.ContentId, file.ContentId);
                        }
                    }
                    finally
                    {
                        Com.Release(attachment);
                    }

                    StaWorker.Touch();
                }
            }
            finally
            {
                Com.Release((object)attachments);
            }

            return pending is null ? Array.Empty<PendingMsg>() : pending;
        }

        private static void CompleteMsgAttachments(object item, IReadOnlyList<PendingMsg> pending)
        {
            var remaining = new List<PendingMsg>(pending);
            dynamic files = ((dynamic)item).Attachments;
            try
            {
                int count = (int)files.Count;
                for (int i = 1; i <= count && remaining.Count != 0; i++)
                {
                    dynamic attachment = files.Item(i);
                    try
                    {
                        if ((int)attachment.Type != OlByValue) { continue; }
                        string name = OutlookSource.ReadAttachmentName((object)attachment, OlByValue);
                        for (int j = 0; j < remaining.Count; j++)
                        {
                            PendingMsg next = remaining[j];
                            if (!string.Equals(name, next.File.Name, StringComparison.Ordinal)) { continue; }
                            // Ищем именно созданное вложение, даже если совпадают имена нескольких файлов.
                            if (!(OutlookProperties.ReadOptional((object)attachment, OutlookProperties.AttachmentData) is byte[] actual)
                                || actual.Length != next.File.Content.Length || !actual.Take(next.Marker.Length).SequenceEqual(next.Marker)) { continue; }
                            OutlookProperties.Set((object)attachment, OutlookProperties.AttachmentData, next.File.Content);
                            remaining.RemoveAt(j);
                            break;
                        }
                    }
                    finally { Com.Release((object)attachment); }
                    StaWorker.Touch();
                }
            }
            finally { Com.Release((object)files); }

            if (remaining.Count != 0)
            {
                throw new InvalidOperationException("Outlook не сохранил файловые вложения MSG. Прежняя копия не заменена.");
            }
        }

        private sealed class PendingMsg
        {
            public PendingMsg(AttachmentContent file, byte[] marker)
            {
                File = file;
                Marker = marker;
            }

            public AttachmentContent File { get; }
            public byte[] Marker { get; }
        }

        internal static string StagingPath(string directory, int index, string name)
        {
            // Имена приходят из календаря. Вложение не должно указать путь, альтернативный поток NTFS или устройство.
            if (name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || name.EndsWith(".", StringComparison.Ordinal)
                || name.EndsWith(" ", StringComparison.Ordinal) || name.Length == 0
                || System.Text.RegularExpressions.Regex.IsMatch(name, @"^(CON|PRN|AUX|NUL|(?:COM|LPT)[0-9¹²³]) *(\.|$)",
                    System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant))
            {
                throw new InvalidOperationException("Вложение имеет недопустимое имя файла. Прежняя копия не изменена.");
            }

            return Path.Combine(directory, index.ToString(CultureInfo.InvariantCulture), name);
        }

        private static void Discard(object ns, string storeId, string? id, string sourceId)
        {
            if (string.IsNullOrEmpty(id)) { return; }
            dynamic? draft = null;
            try
            {
                draft = ((dynamic)ns).GetItemFromID(id, storeId);
                TryDiscard((object)draft, sourceId);
            }
#pragma warning disable CA1031 // Удаление нашего черновика — только по возможности, исходную ошибку не скрываем.
            catch (Exception) { }
#pragma warning restore CA1031
            finally { Com.Release(draft); }
        }

        private static void TryDiscard(object draft, string sourceId)
        {
            try
            {
                if (string.Equals(OutlookProperties.ReadOptional(draft, OutlookProperties.SourceId) as string, sourceId, StringComparison.Ordinal)
                    && string.Equals(OutlookProperties.ReadOptional(draft, OutlookProperties.ContentHash) as string, BridgeCopy.IncompleteStamp, StringComparison.Ordinal)
                    && (int)((dynamic)draft).MeetingStatus == 0)
                {
                    ((dynamic)draft).Delete();
                }
            }
#pragma warning disable CA1031 // Неподтверждённая копия останется с меткой «не дописано».
            catch (Exception) { }
#pragma warning restore CA1031
        }
    }
}
