using System;
using System.Runtime.InteropServices;
using IwoBridge.Core.Sync;

namespace IwoBridge.Outlook
{
    /// <summary>DASL-свойства календаря: одно описание для чтения и записи.</summary>
    internal static class OutlookProperties
    {
        public const string Start = "urn:schemas:calendar:dtstart";
        public const string End = "urn:schemas:calendar:dtend";
        public const string Recurring = "http://schemas.microsoft.com/mapi/id/{00062002-0000-0000-C000-000000000046}/8223000B";
        public const string ClipEnd = "http://schemas.microsoft.com/mapi/id/{00062002-0000-0000-C000-000000000046}/82360040";
        public const string Keywords = "http://schemas.microsoft.com/mapi/string/{00020329-0000-0000-C000-000000000046}/Keywords";
        public const string RtfCompressed = "http://schemas.microsoft.com/mapi/proptag/0x10090102";
        public const string ContentId = "http://schemas.microsoft.com/mapi/proptag/0x3712001F";
        public const string AttachmentLongName = "http://schemas.microsoft.com/mapi/proptag/0x3707001F";
        public const string AttachmentData = "http://schemas.microsoft.com/mapi/proptag/0x37010102";
        public const string AttachmentFlags = "http://schemas.microsoft.com/mapi/proptag/0x37140003";
        public const int MhtmlReference = 4;
        public const string RenderingPosition = "http://schemas.microsoft.com/mapi/proptag/0x370B0003";
        public const int Missing = unchecked((int)0x8004010F); // MAPI_E_NOT_FOUND

        public static readonly string SourceId = Mark(BridgeCopyProperties.SourceId);
        public static readonly string ContentHash = Mark(BridgeCopyProperties.ContentHash);
        public static readonly string SourceFolder = Mark(BridgeCopyProperties.SourceFolder);
        public static readonly string SeriesEndUtc = Mark(BridgeCopyProperties.SeriesEndUtc);
        public const string LastModified = "http://schemas.microsoft.com/mapi/proptag/0x30080040";

        // У Table.Columns нужен тип именованного свойства; PropertyAccessor определяет тип по значению.
        public static string UnicodeColumn(string property) => property + "/0x0000001F";

        private static string Mark(string name) =>
            $"http://schemas.microsoft.com/mapi/string/{BridgeCopyProperties.PropertySetId:B}/{name}";

        public static object? ReadOptional(object item, string property)
        {
            dynamic? accessor = null;
            try
            {
                accessor = ((dynamic)item).PropertyAccessor;
                return accessor.GetProperty(property);
            }
            catch (COMException ex) when (ex.ErrorCode == Missing)
            {
                return null;
            }
            finally
            {
                Com.Release(accessor);
            }
        }

        public static void Set(object item, string property, object value)
        {
            dynamic accessor = ((dynamic)item).PropertyAccessor;
            try
            {
                accessor.SetProperty(property, value);
            }
            finally
            {
                Com.Release(accessor);
            }
        }
    }
}
