namespace ProxmoxIpMonitor.Abstractions.Interfaces;

/// <summary>
///     Named mutual exclusion shared by every instance of the application. A lease expires unless its
///     holder keeps renewing it, so an instance that dies only blocks the others until expiry.
/// </summary>
public interface IDistributedLock
{
	/// <summary>
	///     Waits up to <paramref name="wait" /> (<see cref="Timeout.InfiniteTimeSpan" />: until
	///     <paramref name="ct" /> fires) for the lock; null when another holder kept it meanwhile.
	/// </summary>
	Task<IDistributedLease?> TryAcquireAsync(string name, TimeSpan wait, CancellationToken ct = default);
}

/// <summary>A held lock; disposing it releases the lock.</summary>
public interface IDistributedLease : IAsyncDisposable
{
	/// <summary>
	///     Fires when the lease could not be renewed before it expired: another instance may hold the
	///     lock now, so whatever the lease protects must stop.
	/// </summary>
	CancellationToken Lost { get; }

	/// <summary>
	///     Asks the database whether the lease is still held, and throws when it is not. Call it right
	///     before a write: an instance frozen past the expiry (paused VM) resumes with a
	///     <see cref="Lost" /> token that has not fired yet.
	/// </summary>
	Task ConfirmAsync(CancellationToken ct = default);
}

/// <summary>Names of the locks shared by the instances.</summary>
public static class LockNames
{
	/// <summary>Held during one collection or DNS pass, whoever asked for it.</summary>
	public const string Collection = "collection";

	/// <summary>Held by the instance whose timer drives the collection.</summary>
	public const string CollectionLeader = "leader:collection";
}
