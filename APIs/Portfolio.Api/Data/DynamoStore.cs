using Amazon.DynamoDBv2;
using Amazon.DynamoDBv2.Model;
using Microsoft.EntityFrameworkCore;
using System.IO.Compression;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Portfolio.Api.Models;
using Profile = Portfolio.Api.Models.Portfolio;
using Item = System.Collections.Generic.Dictionary<string, Amazon.DynamoDBv2.Model.AttributeValue>;

namespace Portfolio.Api.Data;

// Scoped with the EF change tracker. Only scalar properties are persisted, never navigation graphs.
public sealed class DynamoStore(IAmazonDynamoDB client, string table)
{
    private readonly Dictionary<object, string> revisions = new(ReferenceEqualityComparer.Instance);
    private static readonly JsonSerializerOptions Json = new()
    {
        TypeInfoResolver = new DefaultJsonTypeInfoResolver
        {
            Modifiers = { info =>
            {
                foreach (var property in info.Properties.ToArray())
                    if (!property.PropertyType.IsValueType && property.PropertyType != typeof(string))
                        info.Properties.Remove(property);
            }}
        }
    };

    internal static Item Key(string pk, string sk = "META") =>
        new() { ["PK"] = new(pk), ["SK"] = new(sk) };

    internal static Item Record(object entity)
    {
        var item = entity switch
        {
            Profile p => Key($"P#{p.Id}"),
            PortfolioLocale l => Key($"P#{l.PortfolioId}", $"L#{l.Language}"),
            PortfolioAsset a => Key($"P#{a.PortfolioId}", $"A#{a.AssetKey}"),
            PortfolioVersion v => Key($"P#{v.PortfolioId}", $"V#{v.VersionNumber:D10}"),
            _ => throw new InvalidOperationException("Unsupported entity")
        };
        var bytes = new MemoryStream();
        using (var gzip = new GZipStream(bytes, CompressionLevel.Fastest, true))
            JsonSerializer.Serialize(gzip, entity, entity.GetType(), Json);
        if (bytes.Length > 395 * 1024)
            throw new InvalidOperationException($"Compressed document exceeds storage limit for {item["PK"].S}.");
        bytes.Position = 0;
        item["Payload"] = new() { B = bytes };
        item["Revision"] = new(Guid.NewGuid().ToString("N"));
        return item;
    }

    internal static Item Link(string pk, string target, string sk = "META")
    {
        var item = Key(pk, sk);
        item["Target"] = new(target);
        return item;
    }

    internal static IEnumerable<Item> Links(object entity)
    {
        switch (entity)
        {
            case Profile p:
                yield return Link($"PERSON#{p.PersonId}", p.Id);
                yield return Link($"OWNER#{p.OwnerId}", p.Id, $"P#{p.Id}");
                if (p.Subdomain != null) yield return Link($"DOMAIN#{p.Subdomain}", p.Id);
                break;
            case PortfolioVersion v:
                var reference = Link($"VERSION#{v.Id}", v.PortfolioId);
                reference["VersionKey"] = new($"V#{v.VersionNumber:D10}");
                yield return reference;
                break;

        }
    }

    internal async Task<Item> Read(string pk, string sk = "META") =>
        (await client.GetItemAsync(new GetItemRequest
        {
            TableName = table, Key = Key(pk, sk), ConsistentRead = true
        })).Item;

    internal async Task<string?> Target(string pk) => (await Read(pk)).GetValueOrDefault("Target")?.S;

    public async Task RequireReadyAsync()
    {
        if (await Target("STORE") != "ready-v1")
            throw new InvalidOperationException($"Portfolio table {table} is not ready. Pause legacy writers and run --migrate-portfolios once before starting the API.");
    }

    internal async Task<List<Item>> Query(string pk, string prefix, bool latest = false)
    {
        var request = new QueryRequest
        {
            TableName = table, ConsistentRead = true,
            KeyConditionExpression = "PK = :pk AND begins_with(SK, :prefix)",
            ExpressionAttributeValues = new() { [":pk"] = new(pk), [":prefix"] = new(prefix) }
        };
        if (latest)
        {
            request.ScanIndexForward = false;
            request.Limit = 1;
            request.ProjectionExpression = "SK";
        }
        List<Item> items = [];
        do
        {
            var page = await client.QueryAsync(request);
            items.AddRange(page.Items);
            request.ExclusiveStartKey = page.LastEvaluatedKey;
        } while (!latest && request.ExclusiveStartKey?.Count > 0);
        return items;
    }

    internal static T Decode<T>(Item item)
    {
        using var gzip = new GZipStream(new MemoryStream(item["Payload"].B.ToArray()), CompressionMode.Decompress);
        return JsonSerializer.Deserialize<T>(gzip, Json)!;
    }

    internal T Track<T>(AppDbContext db, Item item) where T : class
    {
        var value = Decode<T>(item);
        var id = db.Entry(value).Property("Id").CurrentValue;
        var existing = db.Set<T>().Local.FirstOrDefault(x => Equals(db.Entry(x).Property("Id").CurrentValue, id));
        if (existing != null) return existing;
        db.Attach(value);
        revisions[value] = item["Revision"].S;
        return value;
    }

    internal async Task<long> Next(string name)
    {
        var result = await client.UpdateItemAsync(new UpdateItemRequest
        {
            TableName = table, Key = Key($"SEQ#{name}"), UpdateExpression = "ADD CounterValue :one",
            ExpressionAttributeValues = new() { [":one"] = new() { N = "1" } },
            ReturnValues = ReturnValue.UPDATED_NEW
        });
        return long.Parse(result.Attributes["CounterValue"].N);
    }

    internal async Task<int> Save(AppDbContext db, CancellationToken ct)
    {
        var writes = new List<TransactWriteItem>();
        var updated = new Dictionary<object, string>();
        void Insert(Item item) => writes.Add(new() { Put = new()
        {
            TableName = table, Item = item, ConditionExpression = "attribute_not_exists(PK)"
        }});

        foreach (var entry in db.ChangeTracker.Entries().Where(e => e.State is EntityState.Added or EntityState.Modified or EntityState.Deleted).ToList())
        {
            var entity = entry.Entity;
            if (entry.State == EntityState.Added && entity is PortfolioVersion)
                entry.Property("Id").CurrentValue = checked((int)await Next("version"));
            var item = Record(entity);
            updated[entity] = item["Revision"].S;
            if (entry.State == EntityState.Added)
            {
                Insert(item);
                foreach (var link in Links(entity)) Insert(link);
                continue;
            }
            var expected = new Item { [":old"] = new(revisions[entity]) };
            if (entry.State == EntityState.Deleted)
            {
                writes.Add(new() { Delete = new()
                {
                    TableName = table, Key = Key(item["PK"].S, item["SK"].S),
                    ConditionExpression = "Revision = :old", ExpressionAttributeValues = expected
                }});
                continue;
            }
            writes.Add(new() { Put = new()
            {
                TableName = table, Item = item, ConditionExpression = "Revision = :old", ExpressionAttributeValues = expected
            }});
            if (entity is Profile p && entry.OriginalValues.GetValue<string?>("Subdomain") is var old && old != p.Subdomain)
            {
                if (old != null) writes.Add(new() { Delete = new()
                {
                    TableName = table, Key = Key($"DOMAIN#{old}"), ConditionExpression = "#target = :id",
                    ExpressionAttributeNames = new() { ["#target"] = "Target" },
                    ExpressionAttributeValues = new() { [":id"] = new(p.Id) }
                }});
                if (p.Subdomain != null) Insert(Link($"DOMAIN#{p.Subdomain}", p.Id));
            }
        }
        if (writes.Count == 0) return 0;
        if (writes.Count > 100) throw new InvalidOperationException("Too many changes for one atomic DynamoDB write.");
        try
        {
            await client.TransactWriteItemsAsync(new TransactWriteItemsRequest { TransactItems = writes }, ct);
        }
        catch (TransactionCanceledException ex) when (ex.CancellationReasons?.Any(r => r.Code == "ConditionalCheckFailed") == true)
        {
            throw new DbUpdateConcurrencyException("Record changed or unique key already exists.", ex);
        }
        foreach (var pair in updated) revisions[pair.Key] = pair.Value;
        db.ChangeTracker.AcceptAllChanges();
        return updated.Count;
    }
}
