using System;
using System.Globalization;
using IwoBridge.Core.Errors;
using IwoBridge.Core.Sync;
using IwoBridge.Core.Time;
using IwoBridge.Outlook;
using IwoBridge.Wpf.Messages;

namespace IwoBridge.Wpf.Services
{
    /// <summary>Политика вкладки копирования для приёмника Outlook. Сам сеанс STA общий с источником.</summary>
    internal sealed class OutlookCopyDestination : ICopyDestination
    {
        public OutlookCopyDestination(string label, ICopyTarget copyTarget)
        {
            TargetLabel = "Outlook: " + label;
            CopyTarget = copyTarget;
            TimeZone = TargetTimeZone.FromRules(TimeZoneInfo.Local);
        }

        public string TargetLabel { get; }

        public TargetTimeZone TimeZone { get; }

        public ICopyTarget CopyTarget { get; }

        public bool StopsBatch(Exception exception) => NeedsAttention(exception) || OutlookSession.IsConnectionFailure(exception);

        // После таймаута сохранения не выполняем следующие строки по тому же снимку.
        public bool NeedsAttention(Exception exception) => exception is OutlookCopyConflictException || exception is TimeoutException || AccessDenied(exception);

        public bool IsInternalServerError(Exception exception) => false;

        public UserMessage Describe(Exception exception)
        {
            string details = (OperationStep.Of(exception) is string step ? step + ": " : string.Empty)
                + exception.Message + " (0x" + exception.HResult.ToString("X8", CultureInfo.InvariantCulture) + ")";
            if (AccessDenied(exception))
            {
                return new UserMessage("Нет прав на запись в календарь Outlook.",
                    "Откройте календарь в Outlook и проверьте права редактора приёмника.", details);
            }

            return new UserMessage("Не удалось выполнить операцию через Outlook.",
                "Откройте Outlook, закройте его диалоги и перечитайте календарь перед повтором.", details);
        }

        private static bool AccessDenied(Exception exception) => exception.HResult == unchecked((int)0x80070005);
    }
}
