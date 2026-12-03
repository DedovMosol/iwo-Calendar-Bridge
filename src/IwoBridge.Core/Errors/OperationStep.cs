using System;
using System.Threading.Tasks;

namespace IwoBridge.Core.Errors
{
    /// <summary>Контекст сбоя без подмены исключения: повторы и остановка пакета по-прежнему видят исходный тип и код.</summary>
    public static class OperationStep
    {
        private const string Key = "IwoBridge.OperationStep";

        public static string? Of(Exception exception)
        {
            for (Exception? current = exception; current != null; current = current.InnerException)
            {
                if (current.Data[Key] is string step)
                {
                    return step;
                }
            }

            return null;
        }

        private static void Remember(Exception exception, string step)
        {
            if (!exception.Data.IsReadOnly && Of(exception) == null)
            {
                exception.Data[Key] = step;
            }
        }

        public static T Run<T>(string step, Func<T> operation)
        {
            try
            {
                return operation();
            }
            catch (Exception ex) when (!(ex is OperationCanceledException))
            {
                Remember(ex, step);
                throw;
            }
        }

        public static void Run(string step, Action operation) => Run(step, () =>
        {
            operation();
            return true;
        });

        public static async Task<T> RunAsync<T>(string step, Func<Task<T>> operation)
        {
            try
            {
                return await operation().ConfigureAwait(false);
            }
            catch (Exception ex) when (!(ex is OperationCanceledException))
            {
                Remember(ex, step);
                throw;
            }
        }

        public static Task RunAsync(string step, Func<Task> operation) => RunAsync(step, async () =>
        {
            await operation().ConfigureAwait(false);
            return true;
        });
    }
}
