using System.Collections.Concurrent;
using System.Text.Json;
using System.Web;
using ProxmoxIpMonitor.Abstractions.Interfaces;
using ProxmoxIpMonitor.Abstractions.Models;
using ProxmoxIpMonitor.Abstractions.Technical;
using ProxmoxIpMonitor.Adapters.Dns.Technitium;

namespace ProxmoxIpMonitor.Adapters.Tests;

/// <summary>What the instances under test did to the outside world, in order.</summary>
public sealed class ActivityLog
{
	private int _active;

	public ConcurrentQueue<string> Polls { get; } = [];

	public ConcurrentQueue<string> Writes { get; } = [];

	/// <summary>True once two instances were polling or writing at the same time.</summary>
	public bool Overlapped { get; private set; }

	public async Task RunAsync(Func<Task> work)
	{
		if (Interlocked.Increment(ref _active) > 1) Overlapped = true;
		try
		{
			await work();
		}
		finally
		{
			Interlocked.Decrement(ref _active);
		}
	}
}

/// <summary>A hypervisor with a fixed list of guests, seen from one instance.</summary>
public sealed class FakePve(string instance, ActivityLog log, IReadOnlyList<DiscoveredHost> guests) : IPveClient
{
	/// <summary>Awaited during the poll, after it was logged: lets a test hold an instance in the middle of a cycle.</summary>
	public Func<CancellationToken, Task> During { get; set; } = ct => Task.Delay(50, ct);

	public async Task<Attempt<NodeSnapshot>> CollectAsync(PveNode node, IReadOnlyList<string> subnets, CancellationToken ct = default)
	{
		log.Polls.Enqueue(instance);
		await log.RunAsync(() => During(ct));
		return new NodeSnapshot { Hosts = guests };
	}

	public Task<Attempt<string>> TestAsync(PveNode node, CancellationToken ct = default)
	{
		return Task.FromResult<Attempt<string>>("ok");
	}
}

/// <summary>The records of the one zone every instance publishes to.</summary>
public sealed class FakeZone
{
	public ConcurrentDictionary<string, string> Records { get; } = new();
}

/// <summary>The Technitium web API of <see cref="FakeZone" />, seen from one instance.</summary>
public sealed class FakeTechnitium(string instance, ActivityLog log, FakeZone zone) : HttpMessageHandler
{
	/// <summary>Awaited before each write is applied.</summary>
	public Func<CancellationToken, Task> BeforeWrite { get; set; } = ct => Task.Delay(10, ct);

	protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
	{
		if (request.Method == HttpMethod.Get)
		{
			var records = zone.Records.Select(record => new
			{
				type = "A", name = record.Key, ttl = 300, comments = TechnitiumDnsProvider.OwnershipMarker, rData = new { ipAddress = record.Value }
			});
			return FakeHttpMessageHandler.Json(JsonSerializer.Serialize(new { status = "ok", response = new { records } }));
		}

		var form = HttpUtility.ParseQueryString(await request.Content!.ReadAsStringAsync(ct));
		await log.RunAsync(async () =>
		{
			await BeforeWrite(ct);
			log.Writes.Enqueue($"{instance} {request.RequestUri!.Segments[^1]} {form["domain"]}");
			if (request.RequestUri.AbsolutePath.EndsWith("/add", StringComparison.Ordinal)) zone.Records[form["domain"]!] = form["ipAddress"]!;
			else zone.Records.TryRemove(form["domain"]!, out _);
		});
		return FakeHttpMessageHandler.Json("""{"status":"ok"}""");
	}
}
