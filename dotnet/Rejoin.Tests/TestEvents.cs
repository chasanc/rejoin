using Avro;
using Avro.Generic;
using Avro.IO;
using Rejoin.Inbound;

namespace Rejoin.Tests;

// Change events encoded with the real schemas, so the field positions are real. All IDs and values are invented.
public static class TestEvents
{
    public static readonly RecordSchema Contact = Load("ContactChangeEvent");
    public static readonly RecordSchema Certification = Load("Certification__ChangeEvent");
    public static readonly DateTime Committed = Invented.Modified.AddHours(1);

    public static string SchemaJson(string name) =>
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Schemas", name + ".avsc"));

    public static long Milliseconds(DateOnly date) =>
        new DateTimeOffset(date.ToDateTime(default, DateTimeKind.Utc)).ToUnixTimeMilliseconds();

    // Field names are written as Email or Name.FirstName.
    public static byte[] Encode(
        RecordSchema schema,
        string changeType,
        string[] ids,
        Dictionary<string, object?>? fields = null,
        string[]? changed = null,
        string[]? nulled = null,
        DateTime? at = null,
        string? entity = null)
    {
        var headerSchema = (RecordSchema)schema["ChangeEventHeader"].Schema;
        var header = new GenericRecord(headerSchema);
        header.Add("entityName", entity ?? (schema == Contact ? "Contact" : "Certification__c"));
        header.Add("recordIds", ids);
        header.Add("changeType", new GenericEnum((EnumSchema)headerSchema["changeType"].Schema, changeType));
        header.Add("changeOrigin", "invented");
        header.Add("transactionKey", "invented");
        header.Add("sequenceNumber", 1);
        header.Add("commitTimestamp", new DateTimeOffset(at ?? Committed).ToUnixTimeMilliseconds());
        header.Add("commitNumber", 1L);
        header.Add("commitUser", "005000000000001AAA");
        header.Add("nulledFields", nulled ?? []);
        header.Add("diffFields", Array.Empty<string>());
        header.Add("changedFields", changed ?? []);

        var record = Empty(schema);
        record.Add("ChangeEventHeader", header);
        foreach (var (path, value) in fields ?? [])
        {
            if (path.Split('.') is [var parent, var child])
            {
                if (!record.TryGetValue(parent, out var compound) || compound is null)
                {
                    var union = (UnionSchema)schema[parent].Schema;
                    record.Add(parent, compound = Empty(union.Schemas.OfType<RecordSchema>().Single()));
                }
                ((GenericRecord)compound).Add(child, value);
            }
            else
            {
                record.Add(path, value);
            }
        }

        using var stream = new MemoryStream();
        new GenericDatumWriter<GenericRecord>(schema).Write(record, new BinaryEncoder(stream));
        return stream.ToArray();
    }

    public static ChangeEvent Decoded(
        RecordSchema schema,
        string changeType,
        string id,
        Dictionary<string, object?>? fields = null,
        string[]? changed = null,
        string[]? nulled = null,
        DateTime? at = null) =>
        ChangeEventDecoder.Decode(schema, Encode(schema, changeType, [id], fields, changed, nulled, at));

    private static GenericRecord Empty(RecordSchema schema)
    {
        var record = new GenericRecord(schema);
        foreach (var field in schema.Fields)
            record.Add(field.Name, null);
        return record;
    }

    private static RecordSchema Load(string name) => (RecordSchema)Avro.Schema.Parse(SchemaJson(name));
}
