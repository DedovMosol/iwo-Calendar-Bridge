using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Linq;
using System.Threading;
using IwoBridge.App.History;
using IwoBridge.Wpf.Mvvm;
using IwoBridge.Wpf.Services;
using IwoBridge.Wpf.Text;

namespace IwoBridge.Wpf.ViewModels
{
    /// <summary>Строка окна «История»: одна операция.</summary>
    public sealed class HistoryRow
    {
        internal HistoryRow(OperationRecord record)
        {
            Record = record;
            DateTime started = record.StartedUtc.ToLocalTime();
            When = started.ToString("dd.MM.yyyy HH:mm", CultureInfo.InvariantCulture);
            Operation = OperationRecordText.KindName(record.Kind);
            Route = OperationRecordText.Route(record);
            Outcome = record.Outcome == OperationOutcome.Success ? "Готово"
                : record.Outcome == OperationOutcome.Cancelled ? "Остановлено"
                : "Есть проблемы";
            Duration = OperationRecordText.Duration(record.Duration);
            DetailCharacters = (long)Route.Length + record.Period.Length + record.Title.Length + record.Details.Sum(line => (long)line.Length);
        }

        internal OperationRecord Record { get; }

        public string When { get; }

        public string Operation { get; }

        public string Route { get; }

        public string Period => Record.Period;

        public int Created => Record.Created;

        public int Updated => Record.Updated;

        public int Deleted => Record.Deleted;

        public int Failed => Record.Failed;

        public string Outcome { get; }

        public bool IsProblem => Record.Outcome == OperationOutcome.Problem;

        public string Duration { get; }

        public string Title => Record.Title;

        /// <summary>Всё о записи — для панели подробностей и копирования в буфер обмена.</summary>
        public string Details => string.Join(Environment.NewLine, new[]
        {
            Operation + ", " + Record.StartedUtc.ToLocalTime().ToString("dd.MM.yyyy HH:mm:ss", CultureInfo.InvariantCulture) + " (" + Duration + ")",
            Route,
            Record.Period,
            Record.Title,
        }.Where(s => !string.IsNullOrWhiteSpace(s))
            .Concat(Record.Details.Count == 0 ? Array.Empty<string>() : new[] { string.Empty })
            .Concat(Record.Details));

        internal long DetailCharacters { get; }
    }

    /// <summary>
    /// Окно «История»: журнал операций — когда, какая операция, откуда и куда, за какой период, сколько создано,
    /// перезаписано, удалено, сколько не удалось и чем кончилось. Новая операция появляется сверху сразу, пока окно открыто.
    /// </summary>
    public sealed class HistoryViewModel : ObservableObject, IDisposable
    {
        /// <summary>Сколько последних операций показывать: больше человеку не нужно, а окно открывается мгновенно.</summary>
        public const int MaxRows = 1000;

        private readonly IOperationLog _log;
        private readonly SynchronizationContext? _context;

        internal const int MaxDetailCharacters = 1_000_000;

        // Сводка хранит только числа за неделю, не подробности из уже вытесненных строк.
        private readonly List<OperationCount> _week = new List<OperationCount>();
        private DateTime? _firstRecordedUtc;
        private long _detailCharacters;
        private volatile bool _disposed;
        private HistoryRow? _selected;

        public HistoryViewModel(IOperationLog log, IDialogService dialogs)
        {
            _log = log ?? throw new ArgumentNullException(nameof(log));
            if (dialogs is null)
            {
                throw new ArgumentNullException(nameof(dialogs));
            }

            _context = SynchronizationContext.Current;
            Rows = new ObservableCollection<HistoryRow>();
            RefreshCommand = new RelayCommand(Reload);
            ShowFileCommand = new RelayCommand(() => dialogs.ShowFileInFolder(_log.Location!), () => _log.Location != null);
            Reload();
            _log.Recorded += OnRecorded;
        }

        public ObservableCollection<HistoryRow> Rows { get; }

        public RelayCommand RefreshCommand { get; }

        public RelayCommand ShowFileCommand { get; }

        public HistoryRow? Selected
        {
            get => _selected;
            set => SetProperty(ref _selected, value);
        }

        public bool IsEmpty => Rows.Count == 0;

        /// <summary>Где лежит журнал (для подсказки); в демонстрационном режиме — только в памяти.</summary>
        public string LocationText => _log.Location is null
            ? "Демонстрационный режим: журнал только в памяти, до закрытия программы."
            : "Журнал: " + _log.Location;

        /// <summary>
        /// Итог за последние 7 дней одной строкой. Журнал ограничен размером (частые запуски с большими итогами помещаются
        /// в него меньше чем за неделю): если самая старая запись моложе недели, итог честно начинается с неё — «С 23.10.2026 14:30».
        /// </summary>
        public string Summary
        {
            get
            {
                DateTime since = DateTime.UtcNow.AddDays(-7);
                long operations = 0, created = 0, updated = 0, deleted = 0, failed = 0, problems = 0;
                foreach (OperationCount count in _week)
                {
                    if (count.StartedUtc < since)
                    {
                        continue;
                    }

                    operations++;
                    created += count.Created;
                    updated += count.Updated;
                    deleted += count.Deleted;
                    failed += count.Failed;
                    problems += count.IsProblem ? 1 : 0;
                }

                string label = _firstRecordedUtc is DateTime first && first > since
                    ? "С " + first.ToLocalTime().ToString("dd.MM.yyyy HH:mm", CultureInfo.InvariantCulture)
                    : "За 7 дней";
                return label + ": операций " + Number(operations)
                    + ", создано " + Number(created) + ", перезаписано " + Number(updated)
                    + ", удалено " + Number(deleted) + ", не удалось " + Number(failed)
                    + ", с проблемами " + Number(problems) + ".";
            }
        }

        /// <summary>Окно закрыли — модель больше не слушает журнал (журнал живёт дольше окна).</summary>
        public void Dispose()
        {
            _disposed = true;
            _log.Recorded -= OnRecorded;
        }

        private static string Number(long value) => value.ToString("N0", RussianText.Culture);

        private void Reload()
        {
            _week.Clear();
            _firstRecordedUtc = null;
            _detailCharacters = 0;
            Rows.Clear();
            DateTime since = DateTime.UtcNow.AddDays(-7);
            bool canShowMore = true;
            foreach (OperationRecord record in _log.Recent(int.MaxValue))
            {
                Count(record, since);
                if (canShowMore && Rows.Count < MaxRows)
                {
                    var row = new HistoryRow(record);
                    if (Rows.Count == 0 || _detailCharacters + row.DetailCharacters <= MaxDetailCharacters)
                    {
                        Rows.Add(row);
                        _detailCharacters += row.DetailCharacters;
                    }
                    else
                    {
                        canShowMore = false;
                    }
                }
            }

            Selected = Rows.FirstOrDefault();
            RaiseTotals();
        }

        private void OnRecorded(object? sender, OperationRecord record)
        {
            if (_disposed)
            {
                return;
            }

            if (_context != null && SynchronizationContext.Current != _context)
            {
                _context.Post(_ => Add(record), null);
                return;
            }

            Add(record);
        }

        private void Add(OperationRecord record)
        {
            if (_disposed)
            {
                return;
            }

            DateTime since = DateTime.UtcNow.AddDays(-7);
            _week.RemoveAll(count => count.StartedUtc < since);
            Count(record, since);

            var current = new HistoryRow(record);
            Rows.Insert(0, current);
            _detailCharacters += current.DetailCharacters;
            while (Rows.Count > MaxRows || (Rows.Count > 1 && _detailCharacters > MaxDetailCharacters))
            {
                int last = Rows.Count - 1;
                HistoryRow evicted = Rows[last];
                _detailCharacters -= evicted.DetailCharacters;
                Rows.RemoveAt(last);
                if (ReferenceEquals(Selected, evicted))
                {
                    Selected = current;
                }
            }

            RaiseTotals();
        }

        private void Count(OperationRecord record, DateTime since)
        {
            if (_firstRecordedUtc is null || record.StartedUtc < _firstRecordedUtc.Value)
            {
                _firstRecordedUtc = record.StartedUtc;
            }

            if (record.StartedUtc >= since)
            {
                _week.Add(new OperationCount(record));
            }
        }

        private readonly struct OperationCount
        {
            public OperationCount(OperationRecord record)
            {
                StartedUtc = record.StartedUtc;
                Created = record.Created;
                Updated = record.Updated;
                Deleted = record.Deleted;
                Failed = record.Failed;
                IsProblem = record.Outcome == OperationOutcome.Problem;
            }

            public DateTime StartedUtc { get; }
            public int Created { get; }
            public int Updated { get; }
            public int Deleted { get; }
            public int Failed { get; }
            public bool IsProblem { get; }
        }

        private void RaiseTotals()
        {
            OnPropertyChanged(nameof(IsEmpty));
            OnPropertyChanged(nameof(Summary));
        }
    }
}
