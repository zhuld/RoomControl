using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace RoomControl.Api.Data;

/// <summary>SQLite 不支持 DateTimeOffset，核心库与媒体库统一将其存为 UTC ticks。</summary>
internal static class UtcTicksValueConverter
{
    /// <summary>为模型中所有 DateTimeOffset 与可空 DateTimeOffset 属性应用 UTC ticks 转换器。</summary>
    public static void Apply(ModelBuilder modelBuilder)
    {
        var converter = new ValueConverter<DateTimeOffset, long>(
            value => value.UtcDateTime.Ticks,
            ticks => new DateTimeOffset(ticks, TimeSpan.Zero));
        foreach (var property in modelBuilder.Model.GetEntityTypes()
                     .SelectMany(entity => entity.GetProperties())
                     .Where(property =>
                         property.ClrType == typeof(DateTimeOffset) ||
                         property.ClrType == typeof(DateTimeOffset?)))
        {
            property.SetValueConverter(converter);
        }
    }
}
