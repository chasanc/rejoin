using System.Globalization;
using System.Numerics;
using Avro;
using Avro.Generic;
using Avro.IO;

namespace Rejoin.Inbound;

// ChangedFields holds the cleared fields too, nested ones as Name.FirstName.
// Values holds the synced fields that Salesforce owns, null when the event has no value for them.
public sealed record ChangeEvent(
    string Entity,
    string[] RecordIds,
    string ChangeType,
    DateTime CommittedAt,
    string[] ChangedFields,
    Dictionary<string, object?> Values)
{
    public bool IsSynced => Entity is "Contact" or "Certification__c";

    // Salesforce says that records changed, but not how.
    public bool IsGap => ChangeType.StartsWith("GAP_", StringComparison.Ordinal);

    // Too many changes to name the records, so everything has to be read again.
    public bool NeedsFullCopy =>
        IsSynced && (ChangeType == "GAP_OVERFLOW" || RecordIds.Any(id => id.Contains('*')));
}

public static class ChangeEventDecoder
{
    // Only these objects are synced. The SQL-owned fields are left out, because events never write them.
    private static readonly Dictionary<string, string[]> Synced = new()
    {
        ["Contact"] = ["Name.FirstName", "Name.LastName", "Email", "MailingAddress.Country"],
        ["Certification__c"] = ["Name", "Member__c", "Certificate_Type__c", "Issued_On__c"],
    };

    // InvalidDataException means that the event can never be applied by this version.
    public static ChangeEvent Decode(Avro.Schema schema, byte[] payload)
    {
        try
        {
            return Read((RecordSchema)schema, payload);
        }
        catch (Exception error) when (error is not InvalidDataException)
        {
            throw new InvalidDataException($"Cannot decode a change event: {error.Message}", error);
        }
    }

    private static ChangeEvent Read(RecordSchema schema, byte[] payload)
    {
        using var stream = new MemoryStream(payload);
        var record = new GenericDatumReader<GenericRecord>(schema, schema).Read(null!, new BinaryDecoder(stream));
        if (stream.Position != stream.Length)
            throw new InvalidDataException("Cannot decode a change event: bytes are left over");

        var header = (GenericRecord)record["ChangeEventHeader"];
        var entity = (string)header["entityName"];
        var recordIds = ((object[])header["recordIds"]).Cast<string>().ToArray();
        var changeType = ((GenericEnum)header["changeType"]).Value;
        var synced = Synced.GetValueOrDefault(entity);

        if (synced is not null && changeType is not ("CREATE" or "UPDATE" or "DELETE" or "UNDELETE"
            or "GAP_CREATE" or "GAP_UPDATE" or "GAP_DELETE" or "GAP_UNDELETE" or "GAP_OVERFLOW"))
            throw new InvalidDataException($"Unknown change type {changeType} for {entity}");

        return new ChangeEvent(
            entity,
            recordIds,
            changeType,
            DateTimeOffset.FromUnixTimeMilliseconds((long)header["commitTimestamp"]).UtcDateTime,
            ((object[])header["nulledFields"]).Concat((object[])header["changedFields"])
                .SelectMany(bitmap => FieldNames(schema, (string)bitmap)).Distinct().ToArray(),
            (synced ?? []).ToDictionary(path => path, path => Value(record, path.Split('.'))));
    }

    // "0x.." marks top-level fields, "4-0x.." the fields inside the compound field at position 4.
    // The hex is a big-endian number, and its lowest bit is field 0.
    private static IEnumerable<string> FieldNames(RecordSchema schema, string bitmap)
    {
        var prefix = "";
        if (bitmap.Split('-') is [var position, var nested])
        {
            var compound = schema.Fields[int.Parse(position, CultureInfo.InvariantCulture)];
            prefix = compound.Name + ".";
            schema = ((UnionSchema)compound.Schema).Schemas.OfType<RecordSchema>().Single();
            bitmap = nested;
        }

        // The leading zero keeps the number positive.
        var bits = BigInteger.Parse("0" + bitmap[2..], NumberStyles.AllowHexSpecifier);
        for (var field = 0; bits > 0; field++, bits >>= 1)
        {
            if (!bits.IsEven)
                yield return prefix + schema.Fields[field].Name;
        }
    }

    private static object? Value(GenericRecord record, string[] path)
    {
        // A field that the integration user cannot read may be missing from the schema, which must not pass as cleared.
        if (!record.TryGetValue(path[0], out var value))
            throw new InvalidDataException($"The event schema has no field {path[0]}");
        if (path.Length > 1)
            return value is GenericRecord compound ? Value(compound, path[1..]) : null;
        // The only numbers among these fields are dates, as milliseconds since 1970.
        return value is long milliseconds
            ? DateOnly.FromDateTime(DateTimeOffset.FromUnixTimeMilliseconds(milliseconds).UtcDateTime)
            : value;
    }
}
