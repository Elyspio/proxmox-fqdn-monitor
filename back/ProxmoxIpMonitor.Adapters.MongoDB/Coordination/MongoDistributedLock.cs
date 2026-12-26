using System.Collections.Concurrent;
using System.Diagnostics;
using Elyspio.Utils.Telemetry;
using Microsoft.Extensions.Logging;
using MongoDB.Bson;
using MongoDB.Driver;
using ProxmoxIpMonitor.Abstractions.Interfaces;
using ProxmoxIpMonitor.Adapters.MongoDB.Mongo;

namespace ProxmoxIpMonitor.Adapters.MongoDB.Coordination;

/// <summary>
///     Leases in the <c>locks</c> collection: one document per held lock, with an owner and an expiry the
///     holder pushes back every <see cref="RenewInterval" />. Expiries are computed and compared with the
///     MongoDB server clock (<c>$$NOW</c>), so instance clocks never need to agree. Waiters of the same
///     process queue on a local semaphore first, so only one of them polls MongoDB.
/// </summary>
public sealed class MongoDistributedLock(MongoContext context, ILogger<MongoDistributedLock> logger) : IDistributedLock
{
	/// <summary>A release that cannot reach MongoDB must not hold up a shutdown: the lease expires anyway.</summary>
	private static readonly TimeSpan ReleaseTimeout = TimeSpan.FromSeconds(3);

	private readonly ConcurrentDictionary<string, SemaphoreSlim> _local = new();

	// Majority: a lease acknowledged by a primary that then dies must survive the election.
	private readonly IMongoCollection<BsonDocument> _locks = context.Locks.WithWriteConcern(WriteConcern.WMajority);

	private ILogger Logger { get; } = logger;

	internal TimeSpan Ttl { get; init; } = TimeSpan.FromSeconds(30);
	internal TimeSpan RenewInterval { get; init; } = TimeSpan.FromSeconds(10);
	internal TimeSpan PollInterval { get; init; } = TimeSpan.FromSeconds(1);

	/// <inheritdoc />
	public async Task<IDistributedLease?> TryAcquireAsync(string name, TimeSpan wait, CancellationToken ct = default)
	{
		using var trace = logger.Trace($"{Log.F(name)} {Log.F(wait)}");

		var started = Stopwatch.GetTimestamp();
		var local = _local.GetOrAdd(name, _ => new SemaphoreSlim(1, 1));
		if (!await local.WaitAsync(wait, ct)) return null;

		var owner = $"{Environment.MachineName}/{Guid.NewGuid():N}";
		// True from the moment a claim is sent until its answer: MongoDB may have granted it meanwhile.
		var unanswered = false;
		var acquired = false;
		try
		{
			while (true)
			{
				var claimedAt = Stopwatch.GetTimestamp();
				// A primary that vanished with its machine never answers nor closes the connection. Without
				// a limit, the takeover would wait for the operating system to give up on it.
				using var attempt = CancellationTokenSource.CreateLinkedTokenSource(ct);
				attempt.CancelAfter(RenewInterval);
				try
				{
					unanswered = true;
					acquired = await TryClaimAsync(name, owner, attempt.Token);
					unanswered = false;
					if (acquired) return new Lease(this, name, owner, local, claimedAt);
				}
				catch (Exception e) when (attempt.IsCancellationRequested && !ct.IsCancellationRequested)
				{
					logger.LogWarning(e, "MongoDB did not answer the claim of lock {Lock}; trying again", name);
				}

				var remaining = wait == Timeout.InfiniteTimeSpan ? PollInterval : wait - Stopwatch.GetElapsedTime(started);
				if (remaining <= TimeSpan.Zero) return null;

				await Task.Delay(remaining < PollInterval ? remaining : PollInterval, ct);
			}
		}
		finally
		{
			if (!acquired)
			{
				if (unanswered) await TryReleaseAsync(name, owner);
				local.Release();
			}
		}
	}

	/// <summary>
	///     Takes over an expired document, or creates a missing one. MongoDB refuses <c>$expr</c> in an
	///     upsert filter, hence two steps: the creation filters on a fresh owner that no live document
	///     carries, so it collides on <c>_id</c> whenever the lock is held elsewhere. A claim that was granted
	///     but whose answer was lost is recognised by its owner.
	/// </summary>
	private async Task<bool> TryClaimAsync(string name, string owner, CancellationToken ct)
	{
		// The standby instance polls all day long: a plain read keeps that free of failed writes.
		var heldElsewhere = Expiry(name, "$gte").Add("owner", new BsonDocument("$ne", owner));
		if (await _locks.Find(heldElsewhere).AnyAsync(ct)) return false;

		if ((await _locks.UpdateOneAsync(Expiry(name, "$lt"), Extend(owner), cancellationToken: ct)).MatchedCount == 1)
			return true;

		try
		{
			await _locks.UpdateOneAsync(Owned(name, owner), Extend(owner), new UpdateOptions { IsUpsert = true }, ct);
			return true;
		}
		catch (MongoWriteException e) when (e.WriteError.Category == ServerErrorCategory.DuplicateKey)
		{
			return false;
		}
	}

	private async Task<bool> RenewAsync(string name, string owner, CancellationToken ct)
	{
		var result = await _locks.UpdateOneAsync(Owned(name, owner), Extend(owner), cancellationToken: ct);
		return result.MatchedCount == 1;
	}

	/// <summary>Best effort: a lock that could not be released expires on its own after the TTL.</summary>
	private async Task TryReleaseAsync(string name, string owner)
	{
		try
		{
			using var timeout = new CancellationTokenSource(ReleaseTimeout);
			await _locks.DeleteOneAsync(Owned(name, owner), timeout.Token);
		}
		catch (Exception e)
		{
			logger.LogWarning(e, "Could not release lock {Lock}", name);
		}
	}

	private static BsonDocument Owned(string name, string owner)
	{
		return new BsonDocument { { "_id", name }, { "owner", owner } };
	}

	private static BsonDocument Expiry(string name, string comparison)
	{
		return new BsonDocument
		{
			{ "_id", name },
			{ "$expr", new BsonDocument(comparison, new BsonArray { "$expiresAt", "$$NOW" }) }
		};
	}

	private UpdateDefinition<BsonDocument> Extend(string owner)
	{
		return Builders<BsonDocument>.Update.Pipeline(new BsonDocument[]
		{
			new("$set", new BsonDocument
			{
				{ "owner", owner },
				{ "expiresAt", new BsonDocument("$add", new BsonArray { "$$NOW", (long)Ttl.TotalMilliseconds }) }
			})
		});
	}

	private sealed class Lease : IDistributedLease
	{
		private readonly CancellationTokenSource _disposed = new();
		private readonly SemaphoreSlim _local;
		private readonly MongoDistributedLock _locks;
		private readonly CancellationTokenSource _lost = new();
		private readonly string _name;
		private readonly string _owner;
		private readonly Task _renewal;
		private int _released;

		/// <param name="claimedAt">Timestamp taken before the claim was sent: the server TTL started later.</param>
		public Lease(MongoDistributedLock locks, string name, string owner, SemaphoreSlim local, long claimedAt)
		{
			_locks = locks;
			_name = name;
			_owner = owner;
			_local = local;
			ExtendDeadline(claimedAt);

			// The leader keeps its lease for weeks: without this, every renewal would join the trace that acquired it.
			using (ExecutionContext.SuppressFlow())
			{
				_renewal = Task.Run(RenewUntilDisposedAsync);
			}
		}

		public CancellationToken Lost => _lost.Token;

		public async Task ConfirmAsync(CancellationToken ct = default)
		{
			_lost.Token.ThrowIfCancellationRequested();

			var sentAt = Stopwatch.GetTimestamp();
			if (await _locks.RenewAsync(_name, _owner, ct))
			{
				ExtendDeadline(sentAt);
				return;
			}

			await _lost.CancelAsync();
			throw new OperationCanceledException($"Lock '{_name}' was taken over by another instance", _lost.Token);
		}

		public async ValueTask DisposeAsync()
		{
			if (Interlocked.Exchange(ref _released, 1) == 1) return;
			await _disposed.CancelAsync();
			await _renewal;
			if (!_lost.IsCancellationRequested) await _locks.TryReleaseAsync(_name, _owner);
			// The token sources stay undisposed: callers may still read Lost after disposal.
			_local.Release();
		}

		/// <summary>
		///     <see cref="Lost" /> fires on its own at the local deadline, whatever renewals are doing: a
		///     renewal stuck on a slow MongoDB cannot keep a lease alive past its server-side expiry.
		/// </summary>
		private void ExtendDeadline(long sentAt)
		{
			var margin = _locks.Ttl / 6;
			var remaining = _locks.Ttl - margin - Stopwatch.GetElapsedTime(sentAt);
			if (remaining <= TimeSpan.Zero) _lost.Cancel();
			else _lost.CancelAfter(remaining);
		}

		/// <summary>Pushes the deadline back after each renewal; transient failures are retried until the deadline fires.</summary>
		private async Task RenewUntilDisposedAsync()
		{
			var delay = _locks.RenewInterval;
			while (!_disposed.IsCancellationRequested && !_lost.IsCancellationRequested)
				try
				{
					using var attempt = CancellationTokenSource.CreateLinkedTokenSource(_disposed.Token, _lost.Token);
					await Task.Delay(delay, attempt.Token);
					attempt.CancelAfter(_locks.RenewInterval);
					var sentAt = Stopwatch.GetTimestamp();
					if (await _locks.RenewAsync(_name, _owner, attempt.Token))
					{
						ExtendDeadline(sentAt);
						delay = _locks.RenewInterval;
						continue;
					}

					_locks.Logger.LogWarning("Lock {Lock} was taken over before it could be renewed", _name);
					await _lost.CancelAsync();
					return;
				}
				catch (OperationCanceledException) when (_disposed.IsCancellationRequested || _lost.IsCancellationRequested)
				{
					if (_lost.IsCancellationRequested && !_disposed.IsCancellationRequested)
						_locks.Logger.LogError("Lock {Lock} could not be renewed before it expired", _name);
					return;
				}
				catch (Exception e)
				{
					_locks.Logger.LogWarning(e, "Could not renew lock {Lock}; retrying", _name);
					delay = _locks.RenewInterval / 4;
				}
		}
	}
}
