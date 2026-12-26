using Microsoft.AspNetCore.DataProtection;
using MongoDB.Driver;

namespace ToDoList_FS.Services;

public sealed class TfsConnections(IMongoClient mongo, IDataProtectionProvider protection, IConfiguration config)
{
    private record Entry(string Id, string Name, string? Secret, string Version);
    private readonly IMongoCollection<Entry> entries =
        mongo.GetDatabase("Todolist_Paging").GetCollection<Entry>("TfsConnections");

    private IDataProtector Protector(string user) => protection.CreateProtector("Tfs.Pat.v1", user);

    public async Task<(string Name, string Pat, string Version)?> Get(string user, CancellationToken ct)
    {
        var entry = await entries.Find(e => e.Id == user).FirstOrDefaultAsync(ct);
        if (entry == null)
        {
            if (config["Tfs:OwnerId"] == user && config["Tfs:Pat"] is { Length: > 0 } pat)
                return ("", pat, "legacy");
            return null;
        }
        if (entry.Secret == null) return null;
        return (entry.Name, Protector(user).Unprotect(entry.Secret), entry.Version);
    }

    public async Task Save(string user, string name, string? pat, CancellationToken ct)
    {
        // Keep a disconnected marker so removing a connection never restores the legacy PAT.
        var entry = new Entry(user, name, pat == null ? null : Protector(user).Protect(pat), Guid.NewGuid().ToString());
        await entries.ReplaceOneAsync(e => e.Id == user, entry, new ReplaceOptions { IsUpsert = true }, ct);
        var history = mongo.GetDatabase("Todolist_Paging").GetCollection<MongoDB.Bson.BsonDocument>("TfsHistory");
        await history.DeleteManyAsync(Builders<MongoDB.Bson.BsonDocument>.Filter.Eq("User", user), ct);
    }
}
