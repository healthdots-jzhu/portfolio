using Amazon.DynamoDBv2;
using Amazon.DynamoDBv2.Model;
using Microsoft.EntityFrameworkCore;
using Item = System.Collections.Generic.Dictionary<string, Amazon.DynamoDBv2.Model.AttributeValue>;

namespace Portfolio.Api.Data;

public static class PortfolioMigration
{
    // Offline import. The destination must be dedicated to this dataset.
    public static async Task Run(AppDbContext source, IAmazonDynamoDB client, string table, bool migrate)
    {
        var expected = new Dictionary<(string, string), Item>();
        void Add(Item row) => expected.Add((row["PK"].S, row["SK"].S), row);
        void Include(object entity)
        {
            Add(DynamoStore.Record(entity));
            foreach (var link in DynamoStore.Links(entity)) Add(link);
        }
        void Counter(string name, long value)
        {
            var row = DynamoStore.Key($"SEQ#{name}");
            row["CounterValue"] = new() { N = value.ToString() };
            Add(row);
        }

        long lastPortfolio = 0;
        int lastVersion = 0;
        await foreach (var p in source.Portfolios.AsNoTracking().AsAsyncEnumerable())
        {
            Include(p);
            lastPortfolio = Math.Max(lastPortfolio, p.SequentialId);
        }
        await foreach (var l in source.PortfolioLocales.AsNoTracking().AsAsyncEnumerable()) Include(l);
        await foreach (var a in source.PortfolioAssets.AsNoTracking().AsAsyncEnumerable()) Include(a);
        await foreach (var v in source.PortfolioVersions.AsNoTracking().AsAsyncEnumerable())
        {
            Include(v);
            lastVersion = Math.Max(lastVersion, v.Id);
        }
        Counter("portfolio", lastPortfolio);
        Counter("version", lastVersion);
        var marker = DynamoStore.Link("STORE", "ready-v1");
        Add(marker);

        async Task<HashSet<(string, string)>> Missing()
        {
            var missing = expected.Keys.ToHashSet();
            var request = new ScanRequest { TableName = table, ConsistentRead = true };
            do
            {
                var page = await client.ScanAsync(request);
                foreach (var actual in page.Items)
                {
                    var key = (actual["PK"].S, actual["SK"].S);
                    if (!missing.Remove(key) || !Matches(expected[key], actual))
                        throw new InvalidOperationException($"Unexpected or conflicting item {key}. No overwrite allowed.");
                }
                request.ExclusiveStartKey = page.LastEvaluatedKey;
            } while (request.ExclusiveStartKey?.Count > 0);
            return missing;
        }

        async Task Insert(Item item) => await client.PutItemAsync(new PutItemRequest
        {
            TableName = table, Item = item, ConditionExpression = "attribute_not_exists(PK)"
        });

        var pending = await Missing();
        if (migrate && pending.Remove(("STORE", "META")))
        {
            foreach (var key in pending) await Insert(expected[key]);
            if (!(await Missing()).SetEquals([("STORE", "META")]))
                throw new InvalidOperationException("Incomplete import. Keep PostgreSQL active.");
            await Insert(marker);
            pending = await Missing();
        }
        if (pending.Count > 0) throw new InvalidOperationException($"Missing {pending.Count} items in {table}.");
        Console.WriteLine($"Verified {expected.Count} items in {table}, including indexes and counters.");
    }

    private static bool Matches(Item expected, Item actual) =>
        expected.Count == actual.Count && expected.All(pair =>
            actual.TryGetValue(pair.Key, out var value) && (pair.Key switch
            {
                "Revision" => !string.IsNullOrEmpty(value.S),
                "Payload" => value.B != null && pair.Value.B.ToArray().SequenceEqual(value.B.ToArray()),
                _ => pair.Value.S == value.S && pair.Value.N == value.N
            }));
}
