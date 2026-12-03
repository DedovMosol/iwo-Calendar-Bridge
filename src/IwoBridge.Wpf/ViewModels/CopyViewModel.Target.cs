using System;
using System.Collections.Generic;
using System.Linq;
using IwoBridge.Wpf.Services;

namespace IwoBridge.Wpf.ViewModels
{
    public sealed partial class CopyViewModel
    {
        private bool _useOutlookTarget;
        private string? _savedOutlookTargetKey;
        private SourceChoice? _outlookTarget;
        private ICopyDestination? _previewDestination;

        public bool UseOutlookTarget
        {
            get => _useOutlookTarget;
            set { if (value) { SetTargetKind(outlook: true); } }
        }

        public bool UseEwsTarget
        {
            get => !_useOutlookTarget;
            set { if (value) { SetTargetKind(outlook: false); } }
        }

        public bool HasEwsTarget => _target != null;

        internal bool CanStartHiddenWithOutlook => OutlookAvailable && _savedCalendarKey != null && _savedOutlookTargetKey != null;

        public IReadOnlyList<SourceChoice> OutlookTargets { get; private set; } = Array.Empty<SourceChoice>();

        public SourceChoice? OutlookTarget
        {
            get => _outlookTarget;
            set
            {
                // Привязка ComboBox обнуляется при перечитывании списка. Автокопирование не должно терять сохранённую папку.
                if (!_isBusy && !_isLoadingOutlook && value?.OpenDestination != null)
                {
                    SetOutlookTarget(value, restoring: false);
                }
            }
        }

        private void RestoreOutlookTarget() => SetOutlookTarget(OutlookTargets.FirstOrDefault(
            c => string.Equals(c.Key, _savedOutlookTargetKey, StringComparison.OrdinalIgnoreCase)), restoring: true);

        private void SetOutlookTarget(SourceChoice? value, bool restoring)
        {
            if (ReferenceEquals(_outlookTarget, value))
            {
                return;
            }

            bool sameFolder = value != null && _outlookTarget != null
                && string.Equals(value.Key, _outlookTarget.Key, StringComparison.OrdinalIgnoreCase);
            _outlookTarget = value;
            OnPropertyChanged(nameof(OutlookTarget));
            if (sameFolder)
            {
                return;
            }

            if (!restoring)
            {
                _savedOutlookTargetKey = value?.Key;
                Auto.IsEnabled = false; // Новая пара требует ручной проверки прежде, чем снова разрешить расписание.
                SaveSettings();
            }

            if (UseOutlookTarget)
            {
                DestinationChanged();
            }
        }

        private void SetTargetKind(bool outlook)
        {
            if (_useOutlookTarget == outlook || _isBusy || _isLoadingOutlook || (outlook && !OutlookAvailable))
            {
                return;
            }

            _useOutlookTarget = outlook;
            Auto.IsEnabled = false;
            if (outlook)
            {
                SetSourceKind(SourceKind.Outlook);
            }

            OnPropertyChanged(nameof(UseOutlookTarget));
            OnPropertyChanged(nameof(UseEwsTarget));
            DestinationChanged();
            SaveSettings();
        }

        private void DestinationChanged()
        {
            Invalidate();
            OnPropertyChanged(nameof(HasTarget));
            OnPropertyChanged(nameof(TargetLabel));
            OnPropertyChanged(nameof(TimeZoneText));
            Refresh();
        }

        private ICopyDestination? OpenDestination() => UseOutlookTarget
            ? _outlookTarget?.OpenDestination?.Invoke(_outlookCalendar!.Calendar)
            : _target;
    }
}
