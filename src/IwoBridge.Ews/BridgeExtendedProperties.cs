using IwoBridge.Core.Sync;
using Microsoft.Exchange.WebServices.Data;

namespace IwoBridge.Ews
{
    /// <summary>
    /// Именованные расширенные свойства-метки моста. GUID-набор — фиксированная константа продукта
    /// (не данные организации). Используются для опознания копий и защиты от дублей.
    /// </summary>
    internal static class BridgeExtendedProperties
    {
        private static readonly System.Guid PropertySetId = BridgeCopyProperties.PropertySetId;

        public static readonly ExtendedPropertyDefinition SourceId =
            new ExtendedPropertyDefinition(PropertySetId, BridgeCopyProperties.SourceId, MapiPropertyType.String);

        public static readonly ExtendedPropertyDefinition ContentHash =
            new ExtendedPropertyDefinition(PropertySetId, BridgeCopyProperties.ContentHash, MapiPropertyType.String);

        public static readonly ExtendedPropertyDefinition SourceFolder =
            new ExtendedPropertyDefinition(PropertySetId, BridgeCopyProperties.SourceFolder, MapiPropertyType.String);

        public static readonly ExtendedPropertyDefinition JobId =
            new ExtendedPropertyDefinition(PropertySetId, "IwoBridgeJobId", MapiPropertyType.String);

        /// <summary>«1», если правило серии на записи урезано к периоду копирования (начало сдвинуто).</summary>
        public static readonly ExtendedPropertyDefinition SeriesClipped =
            new ExtendedPropertyDefinition(PropertySetId, "IwoBridgeSeriesClipped", MapiPropertyType.String);

        /// <summary>Исходная дата начала серии в источнике (yyyy-MM-dd), если <see cref="SeriesClipped"/>.</summary>
        public static readonly ExtendedPropertyDefinition SeriesStart =
            new ExtendedPropertyDefinition(PropertySetId, "IwoBridgeSeriesStart", MapiPropertyType.String);
    }
}
