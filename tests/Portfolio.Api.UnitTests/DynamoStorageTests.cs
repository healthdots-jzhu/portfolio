using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Amazon.DynamoDBv2;
using Amazon.DynamoDBv2.Model;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Portfolio.Api.Data;
using Portfolio.Api.Models;
using Portfolio.Api.Services;
using Xunit;
using Item = System.Collections.Generic.Dictionary<string, Amazon.DynamoDBv2.Model.AttributeValue>;

namespace Portfolio.Api.UnitTests;

public class DynamoStorageTests
{
    private readonly Microsoft.EntityFrameworkCore.Storage.InMemoryDatabaseRoot root = new();
    private const string databaseName = "legacy";
    private DbContextOptions<AppDbContext> options => new DbContextOptionsBuilder<AppDbContext>()
        .UseInMemoryDatabase(databaseName, root).Options;

    [Fact]
    public async Task MissingStoreCannotWritePortfolioRowsToPostgres()
    {
        using var db = new AppDbContext(options);
        db.Portfolios.Add(new Models.Portfolio { Id = "abc" });
        await Assert.ThrowsAsync<InvalidOperationException>(() => db.SaveChangesAsync());
        Assert.Throws<InvalidOperationException>(() => db.SaveChanges());
        db.ChangeTracker.Clear();
        Assert.Empty(db.Portfolios);
    }

    [Fact]
    public async Task StartupRequiresVerifiedImportAndRestartDoesNotReimport()
    {
        using var client = new TestTable();
        using var source = new AppDbContext(options);
        var store = new DynamoStore(client, "data");
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.RequireReadyAsync());
        await PortfolioMigration.Run(source, client, "data", true);
        await store.RequireReadyAsync();
        using var db = new AppDbContext(options, store);
        db.Portfolios.Add(new Models.Portfolio { Id = "abc", PersonId = "alice" });
        await db.SaveChangesAsync();
        var restarted = new DynamoStore(client, "data");
        await restarted.RequireReadyAsync();
        using var next = new AppDbContext(options, restarted);
        Assert.Equal("abc", (await next.ActiveProfile("alice")).Id);
        Assert.Empty(source.Portfolios);
    }

    [Fact]
    public async Task MigrationPreservesHistoryAndSeparatesUsers()
    {
        using var client = new TestTable();
        using var source = new AppDbContext(options);
        // Populate the legacy schema before exercising the DynamoDB-only application context.
        using var legacy = new DbContext(new DbContextOptionsBuilder().UseModel(source.Model)
            .UseInMemoryDatabase(databaseName, root).Options);
        var user = new User { Id = Guid.NewGuid(), Email = "owner@example.org" };
        legacy.Add(user);
        legacy.Add(new Models.Portfolio { Id = "abc", PersonId = "alice", OwnerId = user.Id, SequentialId = 9 });
        legacy.Add(new PortfolioLocale { PortfolioId = "abc", Language = "fr", ContentJson = "{  \"x\": 2 }" });
        legacy.Add(new PortfolioAsset { PortfolioId = "abc", AssetKey = "abc/photo", FileSize = 765 });
        legacy.Add(new PortfolioVersion { Id = 40, PortfolioId = "abc", VersionNumber = 7, CreatedBy = user.Id, IsDeleted = true });
        await legacy.SaveChangesAsync();
        await PortfolioMigration.Run(source, client, "data", true);
        await PortfolioMigration.Run(source, client, "data", true);
        await PortfolioMigration.Run(source, client, "data", false);
        Assert.Equal(4, client.Rows.Values.Count(i => i.ContainsKey("Payload")));
        using var db = new AppDbContext(options, new DynamoStore(client, "data"));
        var profile = Assert.Single(await db.OwnedProfiles(user.Id));
        Assert.Equal("{  \"x\": 2 }", Assert.Single(profile.Locales).ContentJson);
        Assert.Equal(765, Assert.Single(profile.Assets).FileSize);
        Assert.Null(await db.VersionById(40));
        Assert.Equal(7, await db.LastNumber(profile.Id));
        var version = new PortfolioVersion { PortfolioId = "abc", VersionNumber = 8, CreatedBy = user.Id };
        db.PortfolioVersions.Add(version);
        await db.SaveChangesAsync();
        Assert.Equal(41, version.Id);
        db.ChangeTracker.Clear();
        var saved = await db.VersionById(41, creator: true, profile: true);
        Assert.Equal(user.Email, saved.Creator.Email);
        Assert.Equal("alice", saved.Portfolio.PersonId);
        Assert.Single(await source.PortfolioVersions.AsNoTracking().ToListAsync());
        await Assert.ThrowsAsync<InvalidOperationException>(() => PortfolioMigration.Run(source, client, "data", true));
    }

    [Fact]
    public async Task PostgresTrackerUsesDynamoGeneratedVersionIdWithoutConnecting()
    {
        using var client = new TestTable();
        using var source = new AppDbContext(options);
        await PortfolioMigration.Run(source, client, "data", true);
        using var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>()
            .UseNpgsql("Host=localhost;Port=1;Database=unused").Options, new DynamoStore(client, "data"));
        var version = new PortfolioVersion { PortfolioId = "abc", VersionNumber = 1 };
        db.PortfolioVersions.Add(version);
        await db.SaveChangesAsync();
        Assert.Equal(1, version.Id);
        db.ChangeTracker.Clear();
        Assert.Equal(1, (await db.VersionById(1)).Id);
    }

    [Fact]
    public async Task UserWritesStayRelationalAndStalePortfolioUpdatesFail()
    {
        using var client = new TestTable();
        using var first = new AppDbContext(options, new DynamoStore(client, "data"));
        first.Users.Add(new User { Subject = "subject" });
        await first.SaveChangesAsync();
        Assert.Empty(client.Rows);
        first.Portfolios.Add(new Models.Portfolio { Id = "abc", PersonId = "alice", SequentialId = 1 });
        await first.SaveChangesAsync();
        using var second = new AppDbContext(options, new DynamoStore(client, "data"));
        var stale = await second.ActiveProfile("alice");
        (await first.ById("abc")).DisplayName = "new";
        await first.SaveChangesAsync();
        stale.DisplayName = "old";
        await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => second.SaveChangesAsync());
        using var source = new AppDbContext(options);
        Assert.Single(source.Users);
        Assert.Empty(source.Portfolios);
    }

    [Fact]
    public async Task PublishMakesNewLocaleVisibleOnNextReadWithoutCacheInvalidation()
    {
        using var client = new TestTable();
        using var source = new AppDbContext(options);
        await PortfolioMigration.Run(source, client, "data", true);
        using var db = new AppDbContext(options, new DynamoStore(client, "data"));
        var owner = Guid.NewGuid();
        db.Portfolios.Add(new Models.Portfolio { Id = "abc", PersonId = "alice", OwnerId = owner });
        db.PortfolioLocales.Add(new PortfolioLocale { PortfolioId = "abc", Language = "en", ContentJson = "{}" });
        var version = new PortfolioVersion
        {
            PortfolioId = "abc", VersionNumber = 1, CreatedBy = owner,
            LocaleSnapshot = """{"en":{"title":"Updated"}}"""
        };
        db.PortfolioVersions.Add(version);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var service = new VersionService(db, NullLogger<VersionService>.Instance);
        await service.PublishVersionAsync(version.Id, owner);

        using var reader = new AppDbContext(options, new DynamoStore(client, "data"));
        var profile = await reader.ActiveProfile("alice");
        Assert.Equal("""{"title":"Updated"}""", (await reader.LocaleFor(profile.Id, "en")).ContentJson);
    }

    internal sealed class TestTable() : AmazonDynamoDBClient("test", "test", Amazon.RegionEndpoint.CACentral1)
    {
        internal readonly Dictionary<(string, string), Item> Rows = new();
        private static (string, string) Key(Item i) => (i["PK"].S, i["SK"].S);

        public override Task<ScanResponse> ScanAsync(ScanRequest request, CancellationToken ct) =>
            Task.FromResult(new ScanResponse { Items = Rows.Values.ToList() });

        public override Task<PutItemResponse> PutItemAsync(PutItemRequest request, CancellationToken ct)
        {
            Rows.Add(Key(request.Item), request.Item);
            return Task.FromResult(new PutItemResponse());
        }

        public override Task<GetItemResponse> GetItemAsync(GetItemRequest request, CancellationToken ct) =>
            Task.FromResult(new GetItemResponse { Item = Rows.GetValueOrDefault(Key(request.Key), new Item()) });

        public override Task<QueryResponse> QueryAsync(QueryRequest request, CancellationToken ct)
        {
            var values = request.ExpressionAttributeValues;
            var items = Rows.Where(r => r.Key.Item1 == values[":pk"].S && r.Key.Item2.StartsWith(values[":prefix"].S))
                .OrderByDescending(r => r.Key.Item2).Select(r => r.Value).ToList();
            return Task.FromResult(new QueryResponse { Items = items });
        }

        public override Task<UpdateItemResponse> UpdateItemAsync(UpdateItemRequest request, CancellationToken ct)
        {
            var row = Rows[Key(request.Key)];
            row["CounterValue"].N = (int.Parse(row["CounterValue"].N) + 1).ToString();
            return Task.FromResult(new UpdateItemResponse { Attributes = row });
        }

        public override Task<TransactWriteItemsResponse> TransactWriteItemsAsync(TransactWriteItemsRequest request, CancellationToken ct)
        {
            foreach (var write in request.TransactItems)
            {
                var put = write.Put;
                if (put.ConditionExpression == "attribute_not_exists(PK)") Rows.Add(Key(put.Item), put.Item);
                else if (Rows[Key(put.Item)]["Revision"].S != put.ExpressionAttributeValues[":old"].S)
                    throw new TransactionCanceledException("conflict")
                    {
                        CancellationReasons = new() { new CancellationReason { Code = "ConditionalCheckFailed" } }
                    };
                else Rows[Key(put.Item)] = put.Item;
            }
            return Task.FromResult(new TransactWriteItemsResponse());
        }
    }
}
