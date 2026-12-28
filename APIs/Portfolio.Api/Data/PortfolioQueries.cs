using Microsoft.EntityFrameworkCore;
using Portfolio.Api.Models;
using Profile = Portfolio.Api.Models.Portfolio;

namespace Portfolio.Api.Data;

public partial class AppDbContext
{
    private readonly DynamoStore? portfolioStore;
    internal DynamoStore Store => portfolioStore ??
        throw new InvalidOperationException("Portfolio operations require DynamoDB.");

    public override int SaveChanges(bool acceptAllChangesOnSuccess)
    {
        if (ChangeTracker.Entries().Any(e => e.Entity is not User &&
            e.State is EntityState.Added or EntityState.Modified or EntityState.Deleted))
            throw new InvalidOperationException("Use SaveChangesAsync for DynamoDB portfolio writes.");
        return base.SaveChanges(acceptAllChangesOnSuccess);
    }

    public override Task<int> SaveChangesAsync(bool acceptAllChangesOnSuccess, CancellationToken cancellationToken = default)
    {
        var changes = ChangeTracker.Entries().Where(e => e.State is EntityState.Added or EntityState.Modified or EntityState.Deleted).ToList();
        if (changes.All(e => e.Entity is User)) return base.SaveChangesAsync(acceptAllChangesOnSuccess, cancellationToken);
        if (!acceptAllChangesOnSuccess || changes.Any(e => e.Entity is User))
            throw new InvalidOperationException("Save PostgreSQL user changes separately from portfolio changes.");
        return Store.Save(this, cancellationToken);
    }

    public async Task<Profile?> ById(string id)
    {
        var local = Portfolios.Local.FirstOrDefault(p => p.Id == id);
        if (local != null) return local;
        var item = await Store.Read($"P#{id}");
        return item.Count == 0 ? null : Store.Track<Profile>(this, item);
    }

    public async Task<Profile?> ActiveProfile(string personId, bool locales = false)
    {
        var id = await Store.Target($"PERSON#{personId}");
        if (id == null || await ById(id) is not { IsActive: true } profile) return null;
        if (locales) await LocalesFor(id);
        return profile;
    }

    public async Task<bool> PersonExists(string personId) =>
        await Store.Target($"PERSON#{personId}") != null;

    public async Task<List<Profile>> OwnedProfiles(Guid owner)
    {
        List<Profile> results = [];
        foreach (var link in await Store.Query($"OWNER#{owner}", "P#"))
        {
            if (await ById(link["Target"].S) is not { IsActive: true } profile || profile.OwnerId != owner) continue;
            await LocalesFor(profile.Id);
            await AssetsFor(profile.Id);
            results.Add(profile);
        }
        return results;
    }

    public async Task<List<PortfolioLocale>> LocalesFor(string id) =>
        (await Store.Query($"P#{id}", "L#")).Select(i => Store.Track<PortfolioLocale>(this, i)).ToList();

    public async Task<PortfolioLocale?> LocaleFor(string id, string language)
    {
        var item = await Store.Read($"P#{id}", $"L#{language}");
        return item.Count == 0 ? null : Store.Track<PortfolioLocale>(this, item);
    }

    public async Task<List<PortfolioAsset>> AssetsFor(string id) =>
        (await Store.Query($"P#{id}", "A#")).Select(i => Store.Track<PortfolioAsset>(this, i)).ToList();

    public async Task<int> LastNumber(string id)
    {
        var latest = (await Store.Query($"P#{id}", "V#", latest: true)).SingleOrDefault();
        return latest == null ? 0 : int.Parse(latest["SK"].S[2..]);
    }

    public async Task<PortfolioVersion?> VersionById(int id, bool creator = false, bool profile = false)
    {
        var link = await Store.Read($"VERSION#{id}");
        if (link.Count == 0) return null;
        var item = await Store.Read($"P#{link["Target"].S}", link["VersionKey"].S);
        var version = Store.Track<PortfolioVersion>(this, item);
        if (version.IsDeleted) return null;
        if (creator) await Users.FindAsync(version.CreatedBy);
        if (profile) await ById(version.PortfolioId);
        return version;
    }

    public async Task<List<PortfolioVersion>> VersionsFor(string id, bool creators = false)
    {
        var versions = (await Store.Query($"P#{id}", "V#")).Select(i => Store.Track<PortfolioVersion>(this, i))
                .Where(v => !v.IsDeleted).ToList();
        if (creators)
        {
            var ids = versions.Select(v => v.CreatedBy).Distinct().ToArray();
            await Users.Where(u => ids.Contains(u.Id)).LoadAsync();
        }
        return versions;
    }
}
