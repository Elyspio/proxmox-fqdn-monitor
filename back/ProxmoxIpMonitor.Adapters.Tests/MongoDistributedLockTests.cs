using Microsoft.Extensions.Logging.Abstractions;
using ProxmoxIpMonitor.Abstractions.Interfaces;
using ProxmoxIpMonitor.Adapters.MongoDB.Coordination;
using ProxmoxIpMonitor.Adapters.MongoDB.Mongo;
using Shouldly;
using Xunit;

namespace ProxmoxIpMonitor.Adapters.Tests;

/// <summary>Leases against a real MongoDB: each lock object stands for one instance of the application.</summary>
public sealed class MongoDistributedLockTests(MongoFixture mongo) : IClassFixture<MongoFixture>
{
	private readonly MongoContext _context = MongoFixture.Open(mongo.NewDatabase());

	private MongoDistributedLock Instance(TimeSpan? ttl = null, TimeSpan? renew = null)
	{
		return new MongoDistributedLock(_context, NullLogger<MongoDistributedLock>.Instance)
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

		await MongoFixture.StealAsync(_context, "a", ct);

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

		await MongoFixture.StealAsync(_context, "a", ct);

		await Should.ThrowAsync<OperationCanceledException>(() => held.ConfirmAsync(ct));
		held.Lost.IsCancellationRequested.ShouldBeTrue();
	}

	[Fact]
	public async Task ReleasingALostLeaseLeavesTheNewHolderAlone()
	{
		var ct = TestContext.Current.CancellationToken;
		var held = (await Instance().TryAcquireAsync("a", TimeSpan.Zero, ct)).ShouldNotBeNull();
		await MongoFixture.StealAsync(_context, "a", ct);

		await held.DisposeAsync();

		(await Instance().TryAcquireAsync("a", TimeSpan.Zero, ct)).ShouldBeNull();
	}

	[Fact]
	public void TheDefaultsLetAnotherInstanceTakeOverWithinAMinute()
	{
		var defaults = new MongoDistributedLock(_context, NullLogger<MongoDistributedLock>.Instance);

		(defaults.Ttl + defaults.PollInterval).ShouldBeLessThan(TimeSpan.FromSeconds(45));
		defaults.RenewInterval.ShouldBeLessThan(defaults.Ttl / 2);
	}
}
