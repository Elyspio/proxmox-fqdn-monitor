using Microsoft.Extensions.Logging.Abstractions;
using MongoDB.Bson;
using MongoDB.Driver;
using ProxmoxIpMonitor.Abstractions.Interfaces;
using ProxmoxIpMonitor.Adapters.MongoDB.Coordination;
using ProxmoxIpMonitor.Adapters.MongoDB.Mongo;
using Shouldly;
using Xunit;

namespace ProxmoxIpMonitor.Adapters.Tests;

/// <summary>Leases against a real MongoDB: each lock object stands for one instance of the application.</summary>
public sealed class MongoDistributedLockTests(MongoFixture mongo) : IClassFixture<MongoFixture>
{
	private readonly string _connectionString = mongo.NewDatabase();

	private MongoContext Context => field ??= MongoFixture.Open(_connectionString);

	private MongoDistributedLock Instance(TimeSpan? ttl = null, TimeSpan? renew = null, MongoContext? through = null)
	{
		return new MongoDistributedLock(through ?? Context, NullLogger<MongoDistributedLock>.Instance)
		{
			Ttl = ttl ?? TimeSpan.FromSeconds(30),
			RenewInterval = renew ?? TimeSpan.FromSeconds(10),
			PollInterval = TimeSpan.FromMilliseconds(50)
		};
	}

	[Fact]
	public async Task ALockIsExclusiveAcrossInstancesUntilReleased()
	{
		var ct = TestContext.Current.CancellationToken;
		var second = Instance();
		var held = (await Instance().TryAcquireAsync("a", TimeSpan.Zero, ct)).ShouldNotBeNull();

		(await second.TryAcquireAsync("a", TimeSpan.FromMilliseconds(300), ct)).ShouldBeNull();
		await using var unrelated = (await second.TryAcquireAsync("b", TimeSpan.Zero, ct)).ShouldNotBeNull();

		await held.DisposeAsync();
		await using var next = (await second.TryAcquireAsync("a", TimeSpan.Zero, ct)).ShouldNotBeNull();
	}

	[Fact]
	public async Task OnlyOneOfManyInstancesWinsAFreeLock()
	{
		var ct = TestContext.Current.CancellationToken;

		var leases = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Instance().TryAcquireAsync("a", TimeSpan.Zero, ct)));

		leases.Count(lease => lease is not null).ShouldBe(1);
	}

	[Fact]
	public async Task ARenewedLeaseOutlivesItsTtl()
	{
		var ct = TestContext.Current.CancellationToken;
		await using var held = (await Instance(TimeSpan.FromSeconds(1.5), TimeSpan.FromMilliseconds(200)).TryAcquireAsync("a", TimeSpan.Zero, ct)).ShouldNotBeNull();

		await Task.Delay(TimeSpan.FromSeconds(3), ct);

		(await Instance().TryAcquireAsync("a", TimeSpan.Zero, ct)).ShouldBeNull();
		held.Lost.IsCancellationRequested.ShouldBeFalse();
	}

	[Fact]
	public async Task AHolderThatCannotRenewStopsBeforeAnotherInstanceTakesOver()
	{
		var ct = TestContext.Current.CancellationToken;
		// Never renews: stands for an instance that died, or that no longer reaches MongoDB.
		var held = (await Instance(TimeSpan.FromSeconds(3), TimeSpan.FromMinutes(10)).TryAcquireAsync("a", TimeSpan.Zero, ct)).ShouldNotBeNull();

		await using var takenOver = await Instance().TryAcquireAsync("a", TimeSpan.FromSeconds(10), ct);
		var lostFirst = held.Lost.IsCancellationRequested;

		takenOver.ShouldNotBeNull();
		lostFirst.ShouldBeTrue();
	}

	[Fact]
	public async Task AHolderLearnsThatItsLeaseWasTakenOver()
	{
		var ct = TestContext.Current.CancellationToken;
		await using var held = (await Instance(renew: TimeSpan.FromMilliseconds(100)).TryAcquireAsync("a", TimeSpan.Zero, ct)).ShouldNotBeNull();

		await MongoFixture.StealAsync(Context, "a", ct);

		await Task.Delay(TimeSpan.FromSeconds(5), held.Lost).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing | ConfigureAwaitOptions.ContinueOnCapturedContext);
		held.Lost.IsCancellationRequested.ShouldBeTrue();
	}

	[Fact]
	public async Task ConfirmingFailsAsSoonAsTheLeaseWasTakenOver()
	{
		var ct = TestContext.Current.CancellationToken;
		// The next renewal is far away: only the explicit check can notice.
		await using var held = (await Instance(renew: TimeSpan.FromMinutes(10)).TryAcquireAsync("a", TimeSpan.Zero, ct)).ShouldNotBeNull();
		await held.ConfirmAsync(ct);

		await MongoFixture.StealAsync(Context, "a", ct);

		await Should.ThrowAsync<OperationCanceledException>(() => held.ConfirmAsync(ct));
		held.Lost.IsCancellationRequested.ShouldBeTrue();
	}

	[Fact]
	public async Task ReleasingALostLeaseLeavesTheNewHolderAlone()
	{
		var ct = TestContext.Current.CancellationToken;
		var held = (await Instance().TryAcquireAsync("a", TimeSpan.Zero, ct)).ShouldNotBeNull();
		await MongoFixture.StealAsync(Context, "a", ct);

		await held.DisposeAsync();

		(await Instance().TryAcquireAsync("a", TimeSpan.Zero, ct)).ShouldBeNull();
	}

	[Fact]
	public async Task AClaimThatNeverGetsAnAnswerIsRetried()
	{
		var ct = TestContext.Current.CancellationToken;
		var (proxy, connectionString) = MongoFixture.Through(_connectionString);
		await using var _ = proxy;
		var standby = Instance(renew: TimeSpan.FromMilliseconds(500), through: MongoFixture.Open(connectionString));
		await (await standby.TryAcquireAsync("a", TimeSpan.Zero, ct)).ShouldNotBeNull().DisposeAsync();

		// The primary vanished without closing anything; another one answers new connections.
		proxy.FreezeOpenConnections();

		await using var lease = (await standby.TryAcquireAsync("a", TimeSpan.FromSeconds(20), ct).WaitAsync(TimeSpan.FromSeconds(10), ct)).ShouldNotBeNull();
	}

	[Fact]
	public async Task AClaimWhoseReplyWasLostIsRecognisedByTheNextAttempt()
	{
		var ct = TestContext.Current.CancellationToken;
		var (proxy, connectionString) = MongoFixture.Through(_connectionString);
		await using var _ = proxy;
		var instance = Instance(renew: TimeSpan.FromSeconds(1), through: MongoFixture.Open(connectionString));
		await ExpiredAsync("a", ct);
		proxy.LoseTheNextReplyTo("update");

		// Well below the 30 s TTL: the instance must not wait for its own claim to expire.
		await using var lease = (await instance.TryAcquireAsync("a", TimeSpan.FromSeconds(20), ct).WaitAsync(TimeSpan.FromSeconds(10), ct)).ShouldNotBeNull();

		await lease.ConfirmAsync(ct);
	}

	[Theory]
	[InlineData(true)]
	[InlineData(false)]
	public async Task AnAbandonedClaimDoesNotKeepTheLock(bool cancelled)
	{
		var ct = TestContext.Current.CancellationToken;
		var (proxy, connectionString) = MongoFixture.Through(_connectionString);
		await using var _ = proxy;
		var instance = Instance(renew: TimeSpan.FromSeconds(cancelled ? 10 : 1), through: MongoFixture.Open(connectionString));
		await ExpiredAsync("a", ct);
		proxy.LoseTheNextReplyTo("update");
		using var caller = CancellationTokenSource.CreateLinkedTokenSource(ct);

		// MongoDB grants the lock, but the caller leaves before it learns it: cancelled, or out of patience.
		var claim = instance.TryAcquireAsync("a", TimeSpan.Zero, caller.Token);
		while (await Context.Locks.Find(new BsonDocument { { "_id", "a" }, { "owner", "dead" } }).AnyAsync(ct)) await Task.Delay(20, ct);
		if (cancelled)
		{
			await caller.CancelAsync();
			await Should.ThrowAsync<OperationCanceledException>(() => claim);
		}
		else
		{
			(await claim.WaitAsync(TimeSpan.FromSeconds(10), ct)).ShouldBeNull();
		}

		await using var next = (await Instance().TryAcquireAsync("a", TimeSpan.Zero, ct)).ShouldNotBeNull();
	}

	private Task ExpiredAsync(string name, CancellationToken ct)
	{
		return Context.Locks.InsertOneAsync(
			new BsonDocument { { "_id", name }, { "owner", "dead" }, { "expiresAt", DateTime.UtcNow.AddMinutes(-1) } }, cancellationToken: ct);
	}

	[Fact]
	public void TheDefaultsLetAnotherInstanceTakeOverWithinAMinute()
	{
		var defaults = new MongoDistributedLock(Context, NullLogger<MongoDistributedLock>.Instance);

		(defaults.Ttl + defaults.PollInterval).ShouldBeLessThan(TimeSpan.FromSeconds(45));
		defaults.RenewInterval.ShouldBeLessThan(defaults.Ttl / 2);
	}
}
