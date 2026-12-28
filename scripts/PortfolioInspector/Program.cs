using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Amazon;
using Amazon.DynamoDBv2;
using Amazon.DynamoDBv2.Model;
using Amazon.Runtime;
using Amazon.Runtime.CredentialManagement;

try
{
    var bytes = args switch
    {
        ["decode"] => ReadPayload(JsonNode.Parse(await Console.In.ReadToEndAsync())),
        ["get", var environment, var key, var sortKey, ..] => await Fetch(environment, key, sortKey, args.ElementAtOrDefault(4)),
        _ => throw new ArgumentException("Use scripts/Show-Portfolio.ps1.")
    };
    using var gzip = new GZipStream(new MemoryStream(bytes), CompressionMode.Decompress);
    var record = JsonNode.Parse(gzip)?.AsObject() ?? throw new InvalidDataException("Empty record.");
    foreach (var name in new[] { "ContentJson", "LocaleSnapshot" })
    {
        if (record[name] is not JsonValue field || !field.TryGetValue<string>(out var text)) continue;
        // Preserve malformed JSON as text so the record can still be inspected.
        try { record[name] = JsonNode.Parse(text); }
        catch (JsonException) { Console.Error.WriteLine($"{name} contains invalid JSON. Showing original text."); }
    }
    Console.OutputEncoding = new UTF8Encoding(false);
    Console.WriteLine(record.ToJsonString(new JsonSerializerOptions(JsonSerializerOptions.Default)
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    }));
    return 0;
}
catch (Exception ex)
{
    Console.Error.WriteLine(ex.Message);
    return 1;
}

static byte[] ReadPayload(JsonNode? node)
{
    if (node is JsonObject envelope && envelope["Item"] is JsonObject item) node = item;
    if (node is JsonObject row && row["Payload"] != null) node = row["Payload"];
    if (node is JsonObject binary) node = binary["B"] ?? binary["data"] ?? binary;
    return node switch
    {
        JsonValue value => Convert.FromBase64String(value.GetValue<string>()),
        JsonArray array => array.Select(b => b!.GetValue<byte>()).ToArray(),
        JsonObject indexed when indexed.Count > 0 => Enumerable.Range(0, indexed.Count)
            .Select(i => indexed[i.ToString()]?.GetValue<byte>() ??
                throw new InvalidDataException($"Expected a complete indexed Payload. Missing byte {i}.")).ToArray(),
        _ => throw new InvalidDataException("Expected a DynamoDB record or Payload.")
    };
}

static async Task<byte[]> Fetch(string environment, string pk, string sk, string? profile)
{
    var suffix = environment.ToLowerInvariant() switch
    {
        "local" => "Docker", "development" => "Development", "beta" => "Beta",
        "staging" => "Staging", "prod" => "Prod",
        _ => throw new ArgumentException("Unknown environment.")
    };
    var settings = Path.Combine(AppContext.BaseDirectory, "../../../../../APIs/Portfolio.Api", $"appsettings.{suffix}.json");
    var config = JsonNode.Parse(File.ReadAllText(settings), documentOptions: new()
        { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true })!;
    var table = config["PortfolioStorage"]!["TableName"]!.GetValue<string>();
    using var client = CreateClient(suffix, config, profile);
    async Task<Dictionary<string, AttributeValue>> Get(string partition, string sort)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(suffix == "Docker" ? 8 : 30));
        var response = await client.GetItemAsync(new GetItemRequest
        {
            TableName = table, ConsistentRead = true,
            Key = new() { ["PK"] = new(partition), ["SK"] = new(sort) }
        }, timeout.Token);
        if (response.Item is not { Count: > 0 })
            throw new InvalidOperationException($"No item in {table} for {partition} / {sort}.");
        return response.Item;
    }
    if (pk.StartsWith("PERSON#", StringComparison.Ordinal))
        pk = "P#" + (await Get(pk, "META"))["Target"].S;
    return (await Get(pk, sk))["Payload"].B.ToArray();
}

static AmazonDynamoDBClient CreateClient(string suffix, JsonNode config, string? profile)
{
    if (suffix == "Docker")
        return new AmazonDynamoDBClient("local", "local", new AmazonDynamoDBConfig
        {
            ServiceURL = "http://127.0.0.1:8000", AuthenticationRegion = "ca-central-1", MaxErrorRetry = 0
        });

    var region = RegionEndpoint.GetBySystemName(config["Aws"]!["Region"]!.GetValue<string>());
    if (profile == null) return new AmazonDynamoDBClient(region);
    if (!new CredentialProfileStoreChain().TryGetAWSCredentials(profile, out var credentials))
        throw new InvalidOperationException($"AWS profile '{profile}' is unavailable.");
    return new AmazonDynamoDBClient(credentials, region);
}
