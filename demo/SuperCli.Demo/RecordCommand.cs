using System.Text.Json;
using SuperCli;
using SuperCli.Attributes;

namespace SuperCli.Demo;

/// <summary>
/// A record whose <see cref="Fields"/> is an opaque JSON payload (<see cref="JsonElement"/>).
/// Exercises the raw-JSON passthrough support for dynamic / polytype fields (e.g. bitable records),
/// which no static [Output] shape could otherwise carry.
/// </summary>
[Output]
public class RecordInfo
{
    public string RecordId { get; set; } = "";

    /// <summary>Arbitrary JSON — object / array / number / bool / string / null. Passed through verbatim.</summary>
    public JsonElement Fields { get; set; }
}

/// <summary>
/// A page of records — mixes scalar props, a nullable scalar, and a collection of <c>[Output]</c>
/// records that themselves contain a <see cref="JsonElement"/> property.
/// </summary>
[Output]
public class RecordPage
{
    public bool HasMore { get; set; }
    public string? PageToken { get; set; }
    public List<RecordInfo> Records { get; set; } = new();
}

/// <summary>
/// Demonstrates raw-JSON (<see cref="JsonElement"/>) passthrough in <c>[Output]</c> types.
/// Run with "record list --output json" or "record list --output markdown".
/// </summary>
[Command("record")]
internal partial class RecordCommand
{
    private readonly IOutputFormatter _formatter;
    private readonly MyGlobalOptions _options;

    public RecordCommand(IOutputFormatter formatter, MyGlobalOptions options)
    {
        _formatter = formatter;
        _options = options;
    }

    /// <summary>
    /// Lists sample records whose <c>Fields</c> property carries arbitrary JSON
    /// (objects, arrays, numbers, bools) plus one record with an uninitialized (Undefined) field.
    /// </summary>
    /// <param name="pageSize">Maximum records to return. Overrides the global default page size.</param>
    /// <example>record list --output json</example>
    [Command("list")]
    public void List(int? pageSize = null)
    {
        var records = new List<RecordInfo>
        {
            new()
            {
                RecordId = "rec001",
                Fields = JsonDocument.Parse("""{"姓名":"张三","年龄":30,"复选框":true,"多选":["选项1","选项2"]}""").RootElement,
            },
            new()
            {
                RecordId = "rec002",
                Fields = JsonDocument.Parse("""{"score":98.5,"tags":["a","b"],"nested":{"k":1}}""").RootElement,
            },
            new()
            {
                RecordId = "rec003",
                Fields = default, // JsonValueKind.Undefined — exercises the guard (renders null / (none))
            },
        };

        var limit = pageSize ?? _options.DefaultPageSize ?? records.Count;
        Console.WriteLine(_formatter.Serialize(records.Take(limit).ToList()));
    }

    /// <summary>
    /// Shows a single record page mixing scalars, a nullable scalar, and a JsonElement-bearing collection.
    /// </summary>
    /// <example>record page --output markdown</example>
    [Command("page")]
    public void Page()
    {
        var page = new RecordPage
        {
            HasMore = true,
            PageToken = "next-token",
            Records = new()
            {
                new() { RecordId = "rec001", Fields = JsonDocument.Parse("""{"k":"v","n":42}""").RootElement },
            },
        };

        Console.WriteLine(_formatter.Serialize(page));
    }
}
