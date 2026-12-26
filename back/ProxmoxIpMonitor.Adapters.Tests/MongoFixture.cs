using MongoDB.Bson;
using MongoDB.Driver;
using ProxmoxIpMonitor.Adapters.MongoDB.Mongo;
using Testcontainers.MongoDb;
using Xunit;

namespace ProxmoxIpMonitor.Adapters.Tests;

/// <summary>
///     One real MongoDB for the tests about several instances; each test uses its own database.
///     A replica set, as in production: a standalone server does not support retryable writes.
/// </summary>
public sealed class MongoFixture : IAsyncLifetime
{
	private readonly MongoDbContainer _container = new MongoDbBuilder("mongo:8.0.4").WithReplicaSet().Build();

	public async ValueTask InitializeAsync()
	{
		await _container.StartAsync();
		MongoMappings.Register();
	}

	public async ValueTask DisposeAsync()
	{
		await _container.DisposeAsync();
	}

	/// <summary>Connection string of a database no other test sees.</summary>
	public string NewDatabase()
	{
		return new MongoUrlBuilder(_container.GetConnectionString())
		{
			DatabaseName = $"test-{Guid.NewGuid():N}",
			AuthenticationSource = "admin"
		}.ToString();
	}

	/// <summary>A proxy in front of MongoDB, and <paramref name="connectionString" /> rewritten to go through it.</summary>
	public static (FlakyTcpProxy Proxy, string ConnectionString) Through(string connectionString)
	{
		var url = new MongoUrlBuilder(connectionString);
		var proxy = new FlakyTcpProxy(url.Server.Host, url.Server.Port);
		url.Server = new MongoServerAddress("127.0.0.1", proxy.Port);
		url.DirectConnection = true;
		return (proxy, url.ToString());
	}

	public static MongoContext Open(string connectionString)
	{
		var url = MongoUrl.Create(connectionString);
		return new MongoContext(new MongoClient(url).GetDatabase(url.DatabaseName));
	}

	/// <summary>Gives a lock to someone else behind its holder's back, as after an expiry the holder missed.</summary>
	public static async Task StealAsync(MongoContext context, string name, CancellationToken ct)
	{
		var result = await context.Locks.UpdateOneAsync(
			new BsonDocument("_id", name),
			new BsonDocument("$set", new BsonDocument { { "owner", "other" }, { "expiresAt", DateTime.UtcNow.AddHours(1) } }),
			cancellationToken: ct);
		if (result.MatchedCount != 1) throw new InvalidOperationException($"Lock '{name}' is not held");
	}
}
