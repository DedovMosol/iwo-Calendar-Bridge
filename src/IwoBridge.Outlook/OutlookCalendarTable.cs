using System;
using System.Runtime.InteropServices;
using System.Threading;

namespace IwoBridge.Outlook
{
    /// <summary>Читает только строки основной таблицы папки, не раскрывая повторения и не открывая каждое событие.</summary>
    internal static class OutlookCalendarTable
    {
        // Индексы значений стабильны, даже когда провайдер не принимает необязательный столбец.
        public static void Visit(
            object folder, string[] properties, int requiredCount, CancellationToken cancellationToken,
            Action<object, object?[], bool[]> read)
        {
            dynamic? table = null, columns = null;
            try
            {
                table = ((dynamic)folder).GetTable();
                columns = table.Columns;
                columns.RemoveAll();
                var available = new bool[properties.Length];
                int count = 0;
                for (int i = 0; i < properties.Length; i++)
                {
                    try
                    {
                        Com.Release(columns.Add(properties[i]));
                        available[i] = true;
                        count++;
                    }
                    catch (Exception ex) when (i >= requiredCount && (ex is COMException || ex is ArgumentException) && !OutlookSession.IsFatal(ex))
                    {
                        // У старого провайдера именованное свойство может читаться только у отдельного элемента.
                    }
                }

                while (!(bool)table.EndOfTable)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    StaWorker.Touch();
                    dynamic row = table.GetNextRow();
                    try
                    {
                        object?[] values = (object?[])row.GetValues();
                        if (values.Length != count)
                        {
                            throw new InvalidOperationException("Outlook вернул неполную строку таблицы календаря.");
                        }

                        if (count != properties.Length)
                        {
                            var expanded = new object?[properties.Length];
                            for (int i = 0, j = 0; i < expanded.Length; i++)
                            {
                                if (available[i])
                                {
                                    expanded[i] = values[j++];
                                }
                            }

                            values = expanded;
                        }

                        read((object)row, values, available);
                    }
                    finally
                    {
                        Com.Release(row);
                    }
                }
            }
            finally
            {
                Com.Release(columns);
                Com.Release(table);
            }
        }
    }
}
