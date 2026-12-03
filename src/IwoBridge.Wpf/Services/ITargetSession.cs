using System;
using IwoBridge.App.Cleanup;
using IwoBridge.Core.Sync;
using IwoBridge.Core.Time;
using IwoBridge.Wpf.Messages;

namespace IwoBridge.Wpf.Services
{
    /// <summary>Приёмник для вкладки копирования, независимо от транспорта.</summary>
    public interface ICopyDestination
    {
        string TargetLabel { get; }

        TargetTimeZone TimeZone { get; }

        ICopyTarget CopyTarget { get; }

        UserMessage Describe(Exception exception);

        bool StopsBatch(Exception exception);

        bool NeedsAttention(Exception exception);

        /// <summary>Не ускорять расписание короткими повторами, как при обрыве сети.</summary>
        bool IsInternalServerError(Exception exception);
    }

    /// <summary>Подключение EWS (или демонстрационное): также источник и календарь для очистки.</summary>
    public interface ITargetSession : ICopyDestination, IDisposable
    {
        /// <summary>Адрес ящика или имя учётной записи для подтверждения очистки.</summary>
        string ConfirmationPhrase { get; }

        CleanupRunner Runner { get; }

        ISourceCalendar Source { get; }

        bool IsDemo { get; }
    }
}
