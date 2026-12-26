using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using ProxmoxIpMonitor.Abstractions.Interfaces;

namespace ProxmoxIpMonitor.Core.Services;

/// <summary>
///     Drives <see cref="Collector" /> on the configured interval, on one instance at a time.
///     The instance holding the leader lease runs the timer; the others stand by and take over when
///     it stops, or when its lease expires because it died. Without this, every instance would add
///     its own cycles and multiply the load on Proxmox and the DNS server.
///     The interval is re-read from settings between cycles rather than captured at startup,
///     so changing it in the UI takes effect without a restart.
/// </summary>
public sealed class CollectorHostedService(
	ICollector collector,
	ISettingsRepository settings,
	IDistributedLock locks,
	ILogger<CollectorHostedService> logger) : BackgroundService
{
	private static readonly TimeSpan MinimumInterval = TimeSpan.FromSeconds(15);
	private static readonly TimeSpan FallbackInterval = TimeSpan.FromMinutes(1);
	private static readonly TimeSpan LeaderWait = TimeSpan.FromMinutes(1);
	private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(5);

	protected override async Task ExecuteAsync(CancellationToken stoppingToken)
	{
		logger.LogInformation("Collector started");

		while (!stoppingToken.IsCancellationRequested)
			try
			{
				await using var lease = await locks.TryAcquireAsync(LockNames.CollectionLeader, LeaderWait, stoppingToken);
				if (lease is null) continue;

				logger.LogInformation("This instance now runs the scheduled collection");
				using var leading = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken, lease.Lost);
				await RunCyclesAsync(leading.Token);

				if (!stoppingToken.IsCancellationRequested)
					logger.LogWarning("Leader lease lost; standing by");
			}
			catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
			{
				break;
			}
			catch (Exception e)
			{
				logger.LogError(e, "Could not compete for the scheduled collection; retrying in {Delay}", RetryDelay);
				await Task.Delay(RetryDelay, stoppingToken).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
			}

		logger.LogInformation("Collector stopped");
	}

	/// <summary>Collects until <paramref name="ct" /> fires: the application stops, or leadership is lost.</summary>
	private async Task RunCyclesAsync(CancellationToken ct)
	{
		while (!ct.IsCancellationRequested)
		{
			try
			{
				await collector.CollectNowAsync(ct);
			}
			catch (OperationCanceledException) when (ct.IsCancellationRequested)
			{
				break;
			}
			catch (Exception e)
			{
				// The loop is the only thing keeping the snapshot fresh; it must survive any
				// single failure, including a misconfigured database or DNS provider.
				logger.LogError(e, "Collection cycle failed");
			}

			var delay = await ResolveIntervalAsync(ct);
			await Task.Delay(delay, ct).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
		}
	}

	private async Task<TimeSpan> ResolveIntervalAsync(CancellationToken ct)
	{
		try
		{
			var current = await settings.GetAsync(ct);
			// Floor the interval: a zero or negative value from the settings screen would turn
			// the loop into a hot spin against the Proxmox API.
			return current.PollInterval < MinimumInterval ? MinimumInterval : current.PollInterval;
		}
		catch (Exception e)
		{
			if (!ct.IsCancellationRequested)
				logger.LogError(e, "Could not read the poll interval; falling back to {Fallback}", FallbackInterval);
			return FallbackInterval;
		}
	}
}
