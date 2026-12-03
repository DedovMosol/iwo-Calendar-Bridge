using System;
using IwoBridge.Core.Sync;

namespace IwoBridge.Outlook
{
    /// <summary>Поля <c>RecurrencePattern</c> Outlook, нужные правилу (значения как в объектной модели).</summary>
    internal sealed class OutlookPattern
    {
        public int RecurrenceType { get; set; }

        public int Interval { get; set; }

        public int DayOfWeekMask { get; set; }

        public int DayOfMonth { get; set; }

        public int MonthOfYear { get; set; }

        public int Instance { get; set; }

        public DateTime PatternStartDate { get; set; }

        public DateTime PatternEndDate { get; set; }

        public bool NoEndDate { get; set; }
    }

    /// <summary>
    /// Правило повторения Outlook → правило ядра. Чистая функция — покрыта тестами без Outlook.
    ///  - olRecursDaily (0) с маской дней — это «каждый будний день»: Outlook хранит его как ежедневное с маской,
    ///    переносится еженедельным по этим дням;
    ///  - olRecursWeekly (1), olRecursMonthly (2), olRecursMonthNth (3), olRecursYearly (5), olRecursYearNth (6);
    ///  - у годовых Outlook отдаёт интервал в месяцах (12 — каждый год); «раз в N лет» переносится месячным правилом
    ///    с интервалом 12·N;
    ///  - окончание: NoEndDate — бессрочно, иначе по дате окончания (Outlook заполняет и дату, и число повторений;
    ///    дата однозначна).
    /// </summary>
    internal static class OutlookRecurrenceMapper
    {
        private const int Daily = 0;
        private const int Weekly = 1;
        private const int Monthly = 2;
        private const int MonthNth = 3;
        private const int Yearly = 5;
        private const int YearNth = 6;

        public static RecurrenceRule ToRule(OutlookPattern p)
        {
            if (p is null)
            {
                throw new ArgumentNullException(nameof(p));
            }

            int interval = Math.Max(1, p.Interval);
            DateTime start = p.PatternStartDate.Date;
            DateTime? end = p.NoEndDate ? (DateTime?)null : p.PatternEndDate.Date;
            var days = (WeekDays)p.DayOfWeekMask;
            switch (p.RecurrenceType)
            {
                case Daily when days != WeekDays.None:
                    return new RecurrenceRule(RecurrencePattern.Weekly, 1, start, end, days: days);
                case Daily:
                    return new RecurrenceRule(RecurrencePattern.Daily, interval, start, end);
                case Weekly:
                    return new RecurrenceRule(RecurrencePattern.Weekly, interval, start, end, days: days == WeekDays.None ? DayOf(start) : days);
                case Monthly:
                    return new RecurrenceRule(RecurrencePattern.MonthlyAbsolute, interval, start, end, dayOfMonth: p.DayOfMonth);
                case MonthNth:
                    return new RecurrenceRule(RecurrencePattern.MonthlyRelative, interval, start, end, days: days, week: (WeekOfMonth)p.Instance);
                // «Раз в N лет» (N > 1; Outlook 2010+ отдаёт интервал в месяцах, 24 — раз в два года) у годового правила EWS
                // не выражается — это то же месячное правило с интервалом 12·N от месяца начала серии.
                case Yearly when interval > 12:
                    return new RecurrenceRule(RecurrencePattern.MonthlyAbsolute, interval, start, end, dayOfMonth: p.DayOfMonth);
                case Yearly:
                    return new RecurrenceRule(RecurrencePattern.YearlyAbsolute, 1, start, end, dayOfMonth: p.DayOfMonth, month: p.MonthOfYear);
                case YearNth when interval > 12:
                    return new RecurrenceRule(RecurrencePattern.MonthlyRelative, interval, start, end, days: days, week: (WeekOfMonth)p.Instance);
                case YearNth:
                    return new RecurrenceRule(RecurrencePattern.YearlyRelative, 1, start, end, days: days, month: p.MonthOfYear, week: (WeekOfMonth)p.Instance);
                default:
                    throw new NotSupportedException("Неизвестный вид повторения Outlook: " + p.RecurrenceType + ".");
            }
        }

        /// <summary>Настроить новое правило Outlook; RecurrenceType задаётся до зависящих от него полей.</summary>
        internal static void Apply(object value, RecurrenceRule rule, DateTime localStart, DateTime localEnd)
        {
            dynamic pattern = value;
            int type;
            switch (rule.Pattern)
            {
                case RecurrencePattern.Daily: type = Daily; break;
                case RecurrencePattern.Weekly: type = Weekly; break;
                case RecurrencePattern.MonthlyAbsolute: type = Monthly; break;
                case RecurrencePattern.MonthlyRelative: type = MonthNth; break;
                case RecurrencePattern.YearlyAbsolute: type = Yearly; break;
                case RecurrencePattern.YearlyRelative: type = YearNth; break;
                default: throw new NotSupportedException("Неизвестное правило повторения.");
            }

            pattern.RecurrenceType = type;
            if (type != Yearly && type != YearNth)
            {
                pattern.Interval = rule.Interval;
            }

            if (rule.Days != WeekDays.None)
            {
                pattern.DayOfWeekMask = (int)rule.Days;
            }

            if (rule.DayOfMonth != 0)
            {
                pattern.DayOfMonth = rule.DayOfMonth;
            }

            if (rule.Week != WeekOfMonth.None)
            {
                pattern.Instance = (int)rule.Week;
            }

            if (rule.Month != 0)
            {
                pattern.MonthOfYear = rule.Month;
            }

            pattern.PatternStartDate = rule.StartDate;
            pattern.StartTime = localStart;
            pattern.Duration = checked((int)(localEnd - localStart).TotalMinutes);
            if (rule.EndDate.HasValue)
            {
                pattern.PatternEndDate = rule.EndDate.Value;
            }
            else if (rule.Occurrences.HasValue)
            {
                pattern.Occurrences = rule.Occurrences.Value;
            }
            else
            {
                pattern.NoEndDate = true;
            }
        }

        private static WeekDays DayOf(DateTime date) => (WeekDays)(1 << (int)date.DayOfWeek);
    }
}
