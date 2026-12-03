using System;

namespace IwoBridge.Core.Sync
{
    /// <summary>Имена постоянных меток копии. Outlook и EWS должны узнавать копии друг друга.</summary>
    public static class BridgeCopyProperties
    {
        public static Guid PropertySetId { get; } = new Guid("8E2B2E7A-0D2A-4E6E-9E8C-9C2B1A7F3D10");

        public const string SourceId = "IwoBridgeSourceId";
        public const string ContentHash = "IwoBridgeContentHash";
        public const string SourceFolder = "IwoBridgeSourceFolder";
        public const string SeriesEndUtc = "IwoBridgeSeriesEndUtc";
    }
}
