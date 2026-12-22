using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using Meshmakers.Octo.Runtime.Contracts.RepositoryEntities;

namespace Meshmakers.Octo.ConstructionKit.Models.System.Bot.Generated.System.Bot.v3;

/// <summary>
///     AB#8447: the result record of <c>TenantRepository.Restore-1</c> is serialized as the bare camel-case object of its
///     members (method wire contract, AB#8079), like <see cref="RtRepositoryDumpResultRecord" />.
/// </summary>
[JsonConverter(typeof(RtRecordWireJsonConverter<RtRepositoryRestoreResultRecord>))]
public partial class RtRepositoryRestoreResultRecord;

/// <summary>AB#8447: wire form of the result record of <c>TenantRepository.ExportArchiveData-1</c>.</summary>
[JsonConverter(typeof(RtRecordWireJsonConverter<RtArchiveDataExportResultRecord>))]
public partial class RtArchiveDataExportResultRecord;

/// <summary>AB#8447: wire form of the result record of <c>TenantRepository.ImportArchiveData-1</c>.</summary>
[JsonConverter(typeof(RtRecordWireJsonConverter<RtArchiveDataImportResultRecord>))]
public partial class RtArchiveDataImportResultRecord;

/// <summary>AB#10950: wire form of the result record of <c>TenantRepository.ImportCk-1</c> and <c>ImportFromCatalog-1</c>.</summary>
[JsonConverter(typeof(RtRecordWireJsonConverter<RtCkImportResultRecord>))]
public partial class RtCkImportResultRecord;

/// <summary>AB#10950: wire form of the result record of <c>TenantRepository.ImportRt-1</c>.</summary>
[JsonConverter(typeof(RtRecordWireJsonConverter<RtRtImportResultRecord>))]
public partial class RtRtImportResultRecord;

/// <summary>AB#10950: wire form of a failed archive in the result of <c>TenantRepository.Restore-1</c>.</summary>
[JsonConverter(typeof(RtRecordWireJsonConverter<RtRestoreFailedArchiveRecord>))]
public partial class RtRestoreFailedArchiveRecord;

/// <summary>AB#10950: wire form of a rollup that could not be checked in the result of <c>TenantRepository.Restore-1</c>.</summary>
[JsonConverter(typeof(RtRecordWireJsonConverter<RtRestoreNotCheckedRollupRecord>))]
public partial class RtRestoreNotCheckedRollupRecord;

/// <summary>Wire form of the result record of <c>TenantRepository.GetIndexUpgradeState-1</c>.</summary>
[JsonConverter(typeof(RtRecordWireJsonConverter<RtIndexUpgradeStateResultRecord>))]
public partial class RtIndexUpgradeStateResultRecord;

/// <summary>Wire form of a collection in the result of <c>TenantRepository.GetIndexUpgradeState-1</c>.</summary>
[JsonConverter(typeof(RtRecordWireJsonConverter<RtIndexUpgradeCollectionRecord>))]
public partial class RtIndexUpgradeCollectionRecord;

/// <summary>Wire form of the last run in the result of <c>TenantRepository.GetIndexUpgradeState-1</c>.</summary>
[JsonConverter(typeof(RtRecordWireJsonConverter<RtIndexUpgradeLastRunRecord>))]
public partial class RtIndexUpgradeLastRunRecord;

/// <summary>Wire form of the result record of <c>TenantRepository.StartIndexUpgrade-1</c>.</summary>
[JsonConverter(typeof(RtRecordWireJsonConverter<RtIndexUpgradeStartResultRecord>))]
public partial class RtIndexUpgradeStartResultRecord;

/// <summary>
///     System.Text.Json converter that writes a generated CK record as the bare object of its members, camel-case, in
///     declaration order (<c>{"jobId":…,"rowCount":…}</c>), and reads that form back, instead of the generic shape of
///     <c>RtRecord</c> (CK record id, attribute dictionary). Only the public read/write properties the generator declares
///     on <typeparamref name="TRecord" /> itself are members; unknown JSON properties are ignored.
/// </summary>
/// <typeparam name="TRecord">The generated record class.</typeparam>
public sealed class RtRecordWireJsonConverter<TRecord> : JsonConverter<TRecord> where TRecord : class, new()
{
    private static readonly PropertyInfo[] Members = typeof(TRecord)
        .GetProperties(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
        .Where(p => p is { CanRead: true, CanWrite: true } && p.GetIndexParameters().Length == 0)
        .ToArray();

    /// <inheritdoc />
    public override TRecord? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.Null)
        {
            return null;
        }

        using var document = JsonDocument.ParseValue(ref reader);
        var record = new TRecord();
        foreach (var property in document.RootElement.EnumerateObject())
        {
            var member = Members.FirstOrDefault(m =>
                string.Equals(m.Name, property.Name, StringComparison.OrdinalIgnoreCase));
            if (member == null || property.Value.ValueKind == JsonValueKind.Null)
            {
                continue;
            }

            member.SetValue(record, ReadMember(property.Value, member.PropertyType, options));
        }

        return record;
    }

    // The generator declares array members as IAttributeValueList<T> (AB#10950: the restore details, the model ids of an
    // import); read the JSON array into the concrete list of the engine.
    private static object? ReadMember(JsonElement value, Type type, JsonSerializerOptions options)
    {
        if (type == typeof(IAttributeValueList<string>))
        {
            return new AttributeStringValueList(value.Deserialize<List<string>>(options) ?? []);
        }

        if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(IAttributeValueList<>) &&
            typeof(RtRecord).IsAssignableFrom(type.GetGenericArguments()[0]))
        {
            var elementType = type.GetGenericArguments()[0];
            var items = (global::System.Collections.IEnumerable?)value.Deserialize(typeof(List<>).MakeGenericType(elementType),
                options);
            var records = items?.Cast<RtRecord>().ToList() ?? [];
            return Activator.CreateInstance(typeof(AttributeRecordValueList<>).MakeGenericType(elementType), records);
        }

        return value.Deserialize(type, options);
    }

    /// <inheritdoc />
    public override void Write(Utf8JsonWriter writer, TRecord value, JsonSerializerOptions options)
    {
        writer.WriteStartObject();
        foreach (var member in Members)
        {
            writer.WritePropertyName(JsonNamingPolicy.CamelCase.ConvertName(member.Name));
            JsonSerializer.Serialize(writer, member.GetValue(value), member.PropertyType, options);
        }

        writer.WriteEndObject();
    }
}

/// <summary>Builds the engine's list types for the array members of generated records (AB#10950).</summary>
public static class RtRecordLists
{
    /// <summary>A string array member.</summary>
    public static IAttributeValueList<string> Of(IEnumerable<string> values) => new AttributeStringValueList([.. values]);

    /// <summary>A record array member.</summary>
    public static IAttributeValueList<TRecord> Of<TRecord>(IEnumerable<TRecord> records) where TRecord : RtRecord, new() =>
        new AttributeRecordValueList<TRecord>([.. records.Cast<RtRecord>()]);
}
