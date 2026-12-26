using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using MongoDB.Bson;
using MongoDB.Driver;
using ProxmoxIpMonitor.Abstractions.Interfaces;
using ProxmoxIpMonitor.Abstractions.Models;
using ProxmoxIpMonitor.Adapters.Dns.Technitium;
using ProxmoxIpMonitor.Adapters.MongoDB.Coordination;
using ProxmoxIpMonitor.Adapters.MongoDB.Injections;
using ProxmoxIpMonitor.Adapters.MongoDB.Mongo;
using ProxmoxIpMonitor.Adapters.MongoDB.Protection;
using ProxmoxIpMonitor.Adapters.MongoDB.Repositories;
using ProxmoxIpMonitor.Core.Injections;
using ProxmoxIpMonitor.Core.Services;
using Shouldly;
using Xunit;

namespace ProxmoxIpMonitor.Adapters.Tests;

/// <summary>
///     Two complete instances, wired by the production modules, on one real MongoDB. Proxmox and
///     Technitium are doubles that record which instance polled and wrote.
/// </summary>
public sealed class MultiInstanceTests(MongoFixture mongo) : IClassFixture<MongoFixture>, IAsyncLifetime
{
	private static readonly string MasterKey = DataProtectionMasterKey.GenerateBase64();
	private static readonly TimeSpan Patience = TimeSpan.FromSeconds(15);

	private static readonly DiscoveredHost[] Guests =
	[
		new() { Type = HostType.Vm, VmId = 101, Hostname = "vm-a", Ip = "10.0.0.1" },
		new() { Type = HostType.Vm, VmId = 102, Hostname = "vm-b", Ip = "10.0.0.2" },
		new() { Type = HostType.Container, VmId = 103, Hostname = "ct-c", Ip = "10.0.0.3" }
	];

	private readonly string _connectionString = mongo.NewDatabase();
	private readonly List<Instance> _instances = [];
	private readonly ActivityLog _log = new();
	private readonly FakeZone _zone = new();

	private static CancellationToken Ct => TestContext.Current.CancellationToken;

	private MongoContext Database => MongoFixture.Open(_connectionString);

	public async ValueTask InitializeAsync()
	{
		await Database.Settings.InsertOneAsync(new AppSettings
		{
			PollInterval = TimeSpan.FromMinutes(10),
			ReconciliationEnabled = true,
			DeleteOrphanRecords = true,
			Technitium = new TechnitiumSettings { Enabled = true, BaseUrl = "http://dns.test:5380", Zone = "test", ApiTokenProtected = "token" }
		}, cancellationToken: Ct);
		await Database.Nodes.InsertOneAsync(new PveNode
		{
			DisplayName = "pve", BaseUrl = "https://pve.test:8006", NodeName = "pve", TokenId = "monitor@pve!token", TokenSecretProtected = "token", Enabled = true
		}, cancellationToken: Ct);
	}

	public async ValueTask DisposeAsync()
	{
		foreach (var instance in _instances) await instance.DisposeAsync();
	}

	[Fact]
	public async Task OnlyOneInstanceRunsTheTimer()
	{
		var a = Start("a");
		var b = Start("b");
		await Task.WhenAll(a.Timer.StartAsync(Ct), b.Timer.StartAsync(Ct));

		await UntilAsync(() => _zone.Records.Count == 3, "the first cycle publishes");
		await Task.Delay(TimeSpan.FromSeconds(2), Ct);

		_log.Polls.Count.ShouldBe(1);
		_log.Writes.Count.ShouldBe(3);
		_log.Overlapped.ShouldBeFalse();
		(await Database.CollectionRuns.CountDocumentsAsync(FilterDefinition<CollectionRun>.Empty, cancellationToken: Ct)).ShouldBe(1);
		(await Database.DnsPushes.CountDocumentsAsync(FilterDefinition<DnsPush>.Empty, cancellationToken: Ct)).ShouldBe(1);
	}

	[Fact]
	public async Task EveryInstanceServesTheSameData()
	{
		var a = Start("a");
		var b = Start("b");

		await a.Collector.CollectNowAsync(Ct);

		(await b.Get<IHostRepository>().GetAllAsync(Ct)).ShouldBe(await a.Get<IHostRepository>().GetAllAsync(Ct));
		(await b.Get<IHostRepository>().GetAllAsync(Ct)).Count.ShouldBe(3);
		(await b.Get<ICollectionRunRepository>().GetLatestPerNodeAsync(Ct)).Single().HostsWithIp.ShouldBe(3);
		(await b.Get<IDnsPushRepository>().GetRecentAsync(10, Ct)).Single().Written.ShouldBe(3);
		(await b.Collector.InspectDnsAsync(Ct)).Single().UpToDate.Count.ShouldBe(3);
	}

	[Fact]
	public async Task ManualTriggersOnBothInstancesNeverOverlap()
	{
		var a = Start("a");
		var b = Start("b");

		await Task.WhenAll(
			a.Collector.CollectNowAsync(Ct), b.Collector.CollectNowAsync(Ct),
			a.Collector.PushDnsAsync(Ct), b.Collector.PushDnsAsync(Ct),
			b.Collector.CollectNowAsync(Ct), a.Collector.CollectNowAsync(Ct));

		_log.Overlapped.ShouldBeFalse();
		_log.Polls.Count.ShouldBe(4);
		// Each record once: the passes after the first one find the zone up to date.
		_log.Writes.Count.ShouldBe(3);
		(await Database.IpEvents.CountDocumentsAsync(FilterDefinition<IpEvent>.Empty, cancellationToken: Ct)).ShouldBe(3);
	}

	[Fact]
	public async Task AnInstanceThatDiesInTheMiddleOfACycleIsReplaced()
	{
		// Dead while it holds both leases: no renewal, no release, and its cycle never ends.
		var dead = Start("dead", TimeSpan.FromSeconds(3), TimeSpan.FromMinutes(10));
		dead.Pve.During = _ => Task.Delay(Timeout.InfiniteTimeSpan, Ct);
		await dead.Timer.StartAsync(Ct);
		await UntilAsync(() => _log.Polls.Contains("dead"), "the first instance is in its cycle");

		var survivor = Start("survivor");
		await survivor.Timer.StartAsync(Ct);

		await UntilAsync(() => _zone.Records.Count == 3, "the survivor publishes");
		_log.Writes.ShouldAllBe(write => write.StartsWith("survivor "));
	}

	[Fact]
	public async Task AnInstanceThatStopsHandsOverWithoutWaitingForTheExpiry()
	{
		// Default lease of 30 s: only a release can explain a takeover within the patience of this test.
		var a = Start("a");
		var b = Start("b");
		await a.Timer.StartAsync(Ct);
		await UntilAsync(() => _zone.Records.Count == 3, "the first instance publishes");
		await b.Timer.StartAsync(Ct);

		await a.Timer.StopAsync(Ct);

		await UntilAsync(() => _log.Polls.Contains("b"), "the second instance takes over");
	}

	[Fact]
	public async Task LosingTheLeaseInTheMiddleOfAPublicationStopsTheWrites()
	{
		var a = Start("a", renew: TimeSpan.FromMilliseconds(100));
		var writing = new TaskCompletionSource();
		a.Dns.BeforeWrite = async ct =>
		{
			// The first write goes through; the second is in flight when the lease changes hands.
			if (_log.Writes.IsEmpty) return;
			writing.TrySetResult();
			await Task.Delay(Patience, ct);
		};

		var cycle = a.Collector.CollectNowAsync(Ct);
		await writing.Task.WaitAsync(Patience, Ct);
		await MongoFixture.StealAsync(Database, LockNames.Collection, Ct);

		await Should.ThrowAsync<OperationCanceledException>(() => cycle.WaitAsync(Patience, Ct));
		_log.Writes.Count.ShouldBe(1);
	}

	[Fact]
	public async Task AnInstanceFrozenPastItsLeaseNeitherStoresNorPublishesWhenItResumes()
	{
		// No renewal is due before the end of the poll: as after a VM pause, nothing told the holder yet.
		var a = Start("a", renew: TimeSpan.FromMinutes(10));
		a.Pve.During = ct => MongoFixture.StealAsync(Database, LockNames.Collection, ct);

		await Should.ThrowAsync<OperationCanceledException>(() => a.Collector.CollectNowAsync(Ct));

		_log.Writes.ShouldBeEmpty();
		(await a.Get<IHostRepository>().GetAllAsync(Ct)).ShouldBeEmpty();
	}

	[Fact]
	public async Task AnInstanceThatLosesLeadershipStandsByThenCompetesAgain()
	{
		var a = Start("a", renew: TimeSpan.FromMilliseconds(100));
		await a.Timer.StartAsync(Ct);
		await UntilAsync(() => _zone.Records.Count == 3, "the first cycle publishes");

		await MongoFixture.StealAsync(Database, LockNames.CollectionLeader, Ct);
		await Task.Delay(TimeSpan.FromSeconds(1), Ct);
		_log.Polls.Count.ShouldBe(1);

		// The other holder dies in turn.
		await Database.Locks.UpdateOneAsync(new BsonDocument("_id", LockNames.CollectionLeader),
			new BsonDocument("$set", new BsonDocument("expiresAt", DateTime.UtcNow.AddMinutes(-1))), cancellationToken: Ct);
		await UntilAsync(() => _log.Polls.Count == 2, "the instance leads again");
	}

	[Fact]
	public async Task InstancesStartingTogetherLeaveEveryIndexInPlace()
	{
		foreach (var days in new[] { 90, 30, 60, 7, 14, 21 })
		{
			await Database.Settings.UpdateOneAsync(FilterDefinition<AppSettings>.Empty,
				Builders<AppSettings>.Update.Set(settings => settings.JournalRetentionDays, days), cancellationToken: Ct);

			// Separate initialisers on the same database: what two pods starting together do.
			await Task.WhenAll(Start("a").Indexes.StartAsync(Ct), Start("b").Indexes.StartAsync(Ct), Start("c").Indexes.StartAsync(Ct));

			foreach (var collection in new[] { "ipEvents", "collectionRuns", "dnsPushes" })
			{
				var indexes = await (await Database.Database.GetCollection<BsonDocument>(collection).Indexes.ListAsync(Ct)).ToListAsync(Ct);
				indexes.Single(index => index["name"] == "ttl")["expireAfterSeconds"].ToDouble().ShouldBe(TimeSpan.FromDays(days).TotalSeconds);
			}
		}
	}

	[Fact]
	public async Task ATokenProtectedByOneInstanceIsReadByTheOtherEvenOnAnEmptyKeyRing()
	{
		for (var round = 0; round < 5; round++)
		{
			await Database.DataProtectionKeys.DeleteManyAsync(FilterDefinition<BsonDocument>.Empty, Ct);
			var a = Start("a", protectSecrets: true).Get<ISecretProtector>();
			var b = Start("b", protectSecrets: true).Get<ISecretProtector>();

			// Both create the ring at the same time.
			var tokens = await Task.WhenAll(Task.Run(() => a.Protect("from-a"), Ct), Task.Run(() => b.Protect("from-b"), Ct));

			b.Unprotect(tokens[0]).ShouldBe("from-a");
			a.Unprotect(tokens[1]).ShouldBe("from-b");
		}
	}

	[Fact]
	public async Task ACycleInterruptedBeforeItsHistoryIsStoredLosesNoAddressChange()
	{
		var failing = true;
		var a = Start("a", configure: services => services.AddSingleton<IIpEventRepository>(sp =>
			new InterruptedEvents(ActivatorUtilities.CreateInstance<IpEventRepository>(sp), () => failing)));

		await Should.ThrowAsync<OperationCanceledException>(() => a.Collector.CollectNowAsync(Ct));
		failing = false;
		await a.Collector.CollectNowAsync(Ct);

		(await a.Get<IIpEventRepository>().QueryAsync(new IpEventQuery(), Ct)).Total.ShouldBe(3);
	}

	[Fact]
	public async Task ReadsSurviveAPrimaryThatVanishedWithoutClosingItsConnections()
	{
		var (proxy, connectionString) = MongoFixture.Through(_connectionString);
		await using var _ = proxy;
		// A short value keeps the test fast, and shows that the connection string has the last word.
		var hosts = Start("a", connectionString: $"{connectionString}&socketTimeoutMS=500").Get<IHostRepository>();
		(await hosts.GetAllAsync(Ct)).ShouldBeEmpty();

		proxy.FreezeOpenConnections();

		(await hosts.GetAllAsync(Ct).WaitAsync(TimeSpan.FromSeconds(10), Ct)).ShouldBeEmpty();
	}

	[Fact]
	public async Task AWriteRetriedAfterALostReplyIsAppliedOnce()
	{
		var (proxy, connectionString) = MongoFixture.Through(_connectionString);
		await using var _ = proxy;
		var a = Start("a", connectionString: $"{connectionString}&socketTimeoutMS=500");
		proxy.LoseTheNextReplyTo("insert");

		await a.Get<IIpEventRepository>().AppendManyAsync(
			[
				new IpEvent { HostKey = "k", Hostname = "h", Type = HostType.Vm, NodeName = "pve", Kind = IpEventKind.Appeared, CurrentIp = "10.0.0.1", At = DateTime.UtcNow },
				new IpEvent { HostKey = "k", Hostname = "h", Type = HostType.Vm, NodeName = "pve", Kind = IpEventKind.Changed, CurrentIp = "10.0.0.2", At = DateTime.UtcNow }
			], Ct).WaitAsync(TimeSpan.FromSeconds(10), Ct);

		(await Database.IpEvents.CountDocumentsAsync(FilterDefinition<IpEvent>.Empty, cancellationToken: Ct)).ShouldBe(2);
	}

	[Theory]
	[InlineData("", 10_000)]
	[InlineData("&socketTimeoutMS=45000", 45_000)]
	[InlineData("&sockettimeoutms=0", 0)]
	public void AnUnansweredQueryIsBoundedUnlessTheConnectionStringSaysOtherwise(string option, int expectedMilliseconds)
	{
		var client = Start("a", connectionString: _connectionString + option).Get<IMongoClient>();

		client.Settings.SocketTimeout.ShouldBe(TimeSpan.FromMilliseconds(expectedMilliseconds));
	}

	private Instance Start(string name, TimeSpan? ttl = null, TimeSpan? renew = null, bool protectSecrets = false,
		string? connectionString = null, Action<IServiceCollection>? configure = null)
	{
		var instance = new Instance(name, connectionString ?? _connectionString, _log, _zone, ttl, renew, protectSecrets, configure);
		_instances.Add(instance);
		return instance;
	}

	private static async Task UntilAsync(Func<bool> condition, string what)
	{
		var deadline = DateTime.UtcNow + Patience;
		while (!condition())
		{
			(DateTime.UtcNow < deadline).ShouldBeTrue($"Timed out before: {what}");
			await Task.Delay(50, Ct);
		}
	}

	/// <summary>Cancelled while it stores the history, as when the lease is lost at that moment.</summary>
	private sealed class InterruptedEvents(IIpEventRepository inner, Func<bool> interrupted) : IIpEventRepository
	{
		public Task AppendManyAsync(IReadOnlyCollection<IpEvent> events, CancellationToken ct = default)
		{
			return interrupted() ? Task.FromCanceled(new CancellationToken(true)) : inner.AppendManyAsync(events, ct);
		}

		public Task<Page<IpEvent>> QueryAsync(IpEventQuery query, CancellationToken ct = default)
		{
			return inner.QueryAsync(query, ct);
		}
	}

	private sealed class Instance : IAsyncDisposable
	{
		private readonly ServiceProvider _services;

		public Instance(string name, string connectionString, ActivityLog log, FakeZone zone, TimeSpan? ttl, TimeSpan? renew, bool protectSecrets,
			Action<IServiceCollection>? configure)
		{
			Pve = new FakePve(name, log, Guests);
			Dns = new FakeTechnitium(name, log, zone);

			var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
			{
				["ConnectionStrings:MongoDB"] = connectionString,
				[DataProtectionMasterKey.ConfigurationKey] = MasterKey
			}).Build();

			var services = new ServiceCollection();
			services.AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance);
			services.AddSingleton(typeof(ILogger<>), typeof(NullLogger<>));
			services.AddPersistence(config);
			services.AddCore();
			services.AddSingleton<IPveClient>(Pve);
			services.AddSingleton<IHttpClientFactory>(new FakeHttpClientFactory(Dns));
			services.AddSingleton<IDnsProvider, TechnitiumDnsProvider>();
			if (!protectSecrets) services.AddSingleton<ISecretProtector, PassthroughProtector>();
			services.AddSingleton<IDistributedLock>(sp => new MongoDistributedLock(sp.GetRequiredService<MongoContext>(), NullLogger<MongoDistributedLock>.Instance)
			{
				Ttl = ttl ?? TimeSpan.FromSeconds(30),
				RenewInterval = renew ?? TimeSpan.FromSeconds(10),
				PollInterval = TimeSpan.FromMilliseconds(100)
			});
			configure?.Invoke(services);
			_services = services.BuildServiceProvider();
		}

		public FakePve Pve { get; }

		public FakeTechnitium Dns { get; }

		public ICollector Collector => Get<ICollector>();

		public IHostedService Timer => _services.GetServices<IHostedService>().OfType<CollectorHostedService>().Single();

		public IHostedService Indexes => _services.GetServices<IHostedService>().OfType<MongoIndexInitializer>().Single();

		public T Get<T>() where T : notnull
		{
			return _services.GetRequiredService<T>();
		}

		public async ValueTask DisposeAsync()
		{
			await Timer.StopAsync(new CancellationToken(true));
			await _services.DisposeAsync();
		}
	}
}
