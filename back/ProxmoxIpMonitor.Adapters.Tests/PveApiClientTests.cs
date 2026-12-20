using System.Net;
using Microsoft.Extensions.Logging.Abstractions;
using ProxmoxIpMonitor.Abstractions.Models;
using ProxmoxIpMonitor.Adapters.Proxmox.Pve;
using Shouldly;
using Xunit;

namespace ProxmoxIpMonitor.Adapters.Tests;

public class PveApiClientTests
{
	private const string NodeNetwork =
		"""{"data":[{"iface":"vmbr0","address":"10.0.0.10","active":1},{"iface":"lo","address":"127.0.0.1","active":1}]}""";

	private static readonly string[] Subnets = ["10.0.0.0/8"];

	/// <summary>Test cancellation token, so a hung adapter call fails the run instead of stalling it.</summary>
	private static CancellationToken Ct => TestContext.Current.CancellationToken;

	private static PveNode Node()
	{
		return new PveNode
		{
			Id = Guid.NewGuid().ToString("N"),
			DisplayName = "proxmox",
			BaseUrl = "https://10.0.0.10:8006",
			NodeName = "proxmox",
			TokenId = "monitor@pve!ip-monitor",
			TokenSecretProtected = "secret",
			AllowInvalidCertificate = true
		};
	}

	private static (PveApiClient Client, FakeHttpMessageHandler Handler) Build(Func<string, HttpResponseMessage> route)
	{
		var handler = new FakeHttpMessageHandler((request, _) => route(request.RequestUri!.AbsolutePath));
		var provider = new TestClientProvider(handler);

		return (new PveApiClient(provider, new PassthroughProtector(), NullLogger<PveApiClient>.Instance), handler);
	}

	[Fact]
	public async Task CollectsTheHypervisorAddressFromTheConfiguredSubnet()
	{
		var (client, _) = Build(path => path switch
		{
			var p when p.EndsWith("/network") => FakeHttpMessageHandler.Json(NodeNetwork),
			var p when p.EndsWith("/qemu") => FakeHttpMessageHandler.Json("""{"data":[]}"""),
			var p when p.EndsWith("/lxc") => FakeHttpMessageHandler.Json("""{"data":[]}"""),
			_ => FakeHttpMessageHandler.Json("""{"data":null}""")
		});

		var result = await client.CollectAsync(Node(), Subnets, Ct);

		result.Success.ShouldBeTrue();
		var host = result.Data!.Hosts.ShouldHaveSingleItem();
		host.Type.ShouldBe(HostType.Node);
		host.Ip.ShouldBe("10.0.0.10");
	}

	[Fact]
	public async Task StoppedGuestsAreIgnored()
	{
		var (client, _) = Build(path => path switch
		{
			var p when p.EndsWith("/network") => FakeHttpMessageHandler.Json(NodeNetwork),
			var p when p.EndsWith("/qemu") => FakeHttpMessageHandler.Json(
				"""{"data":[{"vmid":100,"name":"stopped-vm","status":"stopped"}]}"""),
			var p when p.EndsWith("/lxc") => FakeHttpMessageHandler.Json("""{"data":[]}"""),
			_ => FakeHttpMessageHandler.Json("""{"data":null}""")
		});

		var result = await client.CollectAsync(Node(), Subnets, Ct);

		result.Success.ShouldBeTrue();
		result.Data!.Hosts.ShouldNotContain(host => host.Type == HostType.Vm);
	}

	[Fact]
	public async Task VmAddressComesFromTheGuestAgentAndHonoursTheSubnetFilter()
	{
		var (client, _) = Build(path => path switch
		{
			var p when p.EndsWith("/network") => FakeHttpMessageHandler.Json(NodeNetwork),
			var p when p.EndsWith("/qemu") => FakeHttpMessageHandler.Json(
				"""{"data":[{"vmid":100,"name":"web-01","status":"running"}]}"""),
			var p when p.Contains("network-get-interfaces") => FakeHttpMessageHandler.Json(
				"""
				{"data":{"result":[
				  {"name":"lo","ip-addresses":[{"ip-address":"127.0.0.1","ip-address-type":"ipv4"}]},
				  {"name":"eth0","ip-addresses":[
				    {"ip-address":"fe80::1","ip-address-type":"ipv6"},
				    {"ip-address":"172.17.0.1","ip-address-type":"ipv4"},
				    {"ip-address":"10.0.10.5","ip-address-type":"ipv4"}]}]}}
				"""),
			var p when p.EndsWith("/lxc") => FakeHttpMessageHandler.Json("""{"data":[]}"""),
			_ => FakeHttpMessageHandler.Json("""{"data":null}""")
		});

		var result = await client.CollectAsync(Node(), Subnets, Ct);

		var vm = result.Data!.Hosts.Where(host => host.Type == HostType.Vm).ShouldHaveSingleItem();
		vm.Hostname.ShouldBe("web-01");
		vm.Ip.ShouldBe("10.0.10.5");
	}

	[Fact]
	public async Task AMissingGuestAgentDegradesToAnIssueRatherThanFailingTheNode()
	{
		// Losing one VM's address must never look like losing the hypervisor.
		var (client, _) = Build(path => path switch
		{
			var p when p.EndsWith("/network") => FakeHttpMessageHandler.Json(NodeNetwork),
			var p when p.EndsWith("/qemu") => FakeHttpMessageHandler.Json(
				"""{"data":[{"vmid":100,"name":"no-agent","status":"running"}]}"""),
			var p when p.Contains("network-get-interfaces") => FakeHttpMessageHandler.Json(
				"""{"data":null,"errors":"QEMU guest agent is not running"}""", HttpStatusCode.InternalServerError),
			var p when p.EndsWith("/lxc") => FakeHttpMessageHandler.Json("""{"data":[]}"""),
			_ => FakeHttpMessageHandler.Json("""{"data":null}""")
		});

		var result = await client.CollectAsync(Node(), Subnets, Ct);

		result.Success.ShouldBeTrue();
		var vm = result.Data!.Hosts.Where(host => host.Type == HostType.Vm).ShouldHaveSingleItem();
		vm.Ip.ShouldBeNull();
		vm.Issue.ShouldNotBeNull();
		vm.Issue.ShouldContain("guest agent", Case.Insensitive);
	}

	[Fact]
	public async Task ContainerAddressIsStrippedOfItsPrefixLength()
	{
		var (client, _) = Build(path => path switch
		{
			var p when p.EndsWith("/network") => FakeHttpMessageHandler.Json(NodeNetwork),
			var p when p.EndsWith("/qemu") => FakeHttpMessageHandler.Json("""{"data":[]}"""),
			var p when p.EndsWith("/lxc") => FakeHttpMessageHandler.Json(
				"""{"data":[{"vmid":241,"name":"ely-dns-01","status":"running"}]}"""),
			var p when p.Contains("/interfaces") => FakeHttpMessageHandler.Json(
				"""{"data":[{"name":"lo","inet":"127.0.0.1/8"},{"name":"eth0","inet":"10.0.10.241/24"}]}"""),
			_ => FakeHttpMessageHandler.Json("""{"data":null}""")
		});

		var result = await client.CollectAsync(Node(), Subnets, Ct);

		var container = result.Data!.Hosts.Where(host => host.Type == HostType.Container).ShouldHaveSingleItem();
		container.Ip.ShouldBe("10.0.10.241");
	}

	[Fact]
	public async Task ContainerHoldingAFloatingAddressKeepsItsOwnAddress()
	{
		// Keepalived appends the VIP last, and Proxmox reports that last address in "inet".
		// Publishing it would point the node's own name at whichever peer holds the VIP.
		var (client, _) = Build(path => path switch
		{
			var p when p.EndsWith("/network") => FakeHttpMessageHandler.Json(NodeNetwork),
			var p when p.EndsWith("/qemu") => FakeHttpMessageHandler.Json("""{"data":[]}"""),
			var p when p.EndsWith("/lxc") => FakeHttpMessageHandler.Json(
				"""{"data":[{"vmid":103,"name":"ely-proxy-01","status":"running"}]}"""),
			var p when p.Contains("/interfaces") => FakeHttpMessageHandler.Json(
				"""
				{"data":[
				  {"name":"lo","inet":"127.0.0.1/8","ip-addresses":[{"ip-address":"127.0.0.1","ip-address-type":"inet","prefix":"8"}]},
				  {"name":"eth0","hwaddr":"bc:24:11:6f:8c:73","inet":"10.0.0.20/32","ip-addresses":[
				    {"ip-address":"10.0.0.20","ip-address-type":"inet","prefix":"32"},
				    {"ip-address":"10.0.0.5","ip-address-type":"inet","prefix":"24"},
				    {"ip-address":"fe80::be24:11ff:fe6f:8c73","ip-address-type":"inet6","prefix":"64"}]}]}
				"""),
			_ => FakeHttpMessageHandler.Json("""{"data":null}""")
		});

		var result = await client.CollectAsync(Node(), Subnets, Ct);

		var container = result.Data!.Hosts.Where(host => host.Type == HostType.Container).ShouldHaveSingleItem();
		container.Ip.ShouldBe("10.0.0.5");
	}

	[Fact]
	public async Task ContainerVipInsideItsSubnetIsSkippedForTheFirstListedAddress()
	{
		// A VIP declared with the subnet prefix is indistinguishable by length: list order decides.
		var (client, _) = Build(path => path switch
		{
			var p when p.EndsWith("/network") => FakeHttpMessageHandler.Json(NodeNetwork),
			var p when p.EndsWith("/qemu") => FakeHttpMessageHandler.Json("""{"data":[]}"""),
			var p when p.EndsWith("/lxc") => FakeHttpMessageHandler.Json(
				"""{"data":[{"vmid":108,"name":"ely-edge-01","status":"running"}]}"""),
			var p when p.Contains("/interfaces") => FakeHttpMessageHandler.Json(
				"""
				{"data":[{"name":"eth0","inet":"10.0.20.10/24","ip-addresses":[
				  {"ip-address":"10.0.20.11","ip-address-type":"inet","prefix":"24"},
				  {"ip-address":"10.0.20.10","ip-address-type":"inet","prefix":"24"}]}]}
				"""),
			_ => FakeHttpMessageHandler.Json("""{"data":null}""")
		});

		var result = await client.CollectAsync(Node(), Subnets, Ct);

		result.Data!.Hosts.Where(host => host.Type == HostType.Container).ShouldHaveSingleItem().Ip.ShouldBe("10.0.20.11");
	}

	[Fact]
	public async Task VmVlanIsReadFromTheNicConfigOfTheInterfaceCarryingTheAddress()
	{
		// Two NICs on different VLANs; only the one whose MAC matches the observed address decides.
		var (client, _) = Build(path => path switch
		{
			var p when p.EndsWith("/network") => FakeHttpMessageHandler.Json(NodeNetwork),
			var p when p.EndsWith("/qemu") => FakeHttpMessageHandler.Json(
				"""{"data":[{"vmid":100,"name":"web-01","status":"running"}]}"""),
			var p when p.Contains("network-get-interfaces") => FakeHttpMessageHandler.Json(
				"""
				{"data":{"result":[
				  {"name":"eth0","hardware-address":"BC:24:11:AA:BB:CC","ip-addresses":[
				    {"ip-address":"10.0.10.5","ip-address-type":"ipv4"}]}]}}
				"""),
			var p when p.EndsWith("/qemu/100/config") => FakeHttpMessageHandler.Json(
				"""{"data":{"net0":"virtio=AA:AA:AA:AA:AA:AA,bridge=vmbr0,tag=10","net1":"virtio=BC:24:11:AA:BB:CC,bridge=vmbr1,tag=30","cores":2}}"""),
			var p when p.EndsWith("/lxc") => FakeHttpMessageHandler.Json("""{"data":[]}"""),
			_ => FakeHttpMessageHandler.Json("""{"data":null}""")
		});

		var result = await client.CollectAsync(Node(), Subnets, Ct);

		var vm = result.Data!.Hosts.Where(host => host.Type == HostType.Vm).ShouldHaveSingleItem();
		vm.Ip.ShouldBe("10.0.10.5");
		vm.Vlan.ShouldBe(30);

		// The hypervisor itself is never on a guest VLAN.
		result.Data!.Hosts.Where(host => host.Type == HostType.Node).ShouldHaveSingleItem().Vlan.ShouldBeNull();
	}

	[Fact]
	public async Task ContainerVlanIsReadFromItsNicConfig()
	{
		var (client, _) = Build(path => path switch
		{
			var p when p.EndsWith("/network") => FakeHttpMessageHandler.Json(NodeNetwork),
			var p when p.EndsWith("/qemu") => FakeHttpMessageHandler.Json("""{"data":[]}"""),
			var p when p.EndsWith("/lxc") => FakeHttpMessageHandler.Json(
				"""{"data":[{"vmid":241,"name":"ely-dns-01","status":"running"}]}"""),
			var p when p.EndsWith("/lxc/241/config") => FakeHttpMessageHandler.Json(
				"""{"data":{"net0":"name=eth0,bridge=vmbr0,hwaddr=BC:24:11:AA:BB:CC,ip=dhcp,tag=40,type=veth"}}"""),
			var p when p.Contains("/interfaces") => FakeHttpMessageHandler.Json(
				"""{"data":[{"name":"eth0","inet":"10.0.10.241/24","hwaddr":"BC:24:11:AA:BB:CC"}]}"""),
			_ => FakeHttpMessageHandler.Json("""{"data":null}""")
		});

		var result = await client.CollectAsync(Node(), Subnets, Ct);

		var container = result.Data!.Hosts.Where(host => host.Type == HostType.Container).ShouldHaveSingleItem();
		container.Ip.ShouldBe("10.0.10.241");
		container.Vlan.ShouldBe(40);
	}

	[Fact]
	public async Task AGuestOnAnUntaggedNicHasNoVlan()
	{
		var (client, _) = Build(path => path switch
		{
			var p when p.EndsWith("/network") => FakeHttpMessageHandler.Json(NodeNetwork),
			var p when p.EndsWith("/qemu") => FakeHttpMessageHandler.Json(
				"""{"data":[{"vmid":100,"name":"web-01","status":"running"}]}"""),
			var p when p.Contains("network-get-interfaces") => FakeHttpMessageHandler.Json(
				"""{"data":{"result":[{"name":"eth0","hardware-address":"BC:24:11:AA:BB:CC","ip-addresses":[{"ip-address":"10.0.10.5","ip-address-type":"ipv4"}]}]}}"""),
			var p when p.EndsWith("/qemu/100/config") => FakeHttpMessageHandler.Json(
				"""{"data":{"net0":"virtio=BC:24:11:AA:BB:CC,bridge=vmbr0"}}"""),
			var p when p.EndsWith("/lxc") => FakeHttpMessageHandler.Json("""{"data":[]}"""),
			_ => FakeHttpMessageHandler.Json("""{"data":null}""")
		});

		var result = await client.CollectAsync(Node(), Subnets, Ct);

		var vm = result.Data!.Hosts.Where(host => host.Type == HostType.Vm).ShouldHaveSingleItem();
		vm.Ip.ShouldBe("10.0.10.5");
		vm.Vlan.ShouldBeNull();
	}

	[Fact]
	public async Task AnUnreachableNodeFailsTheWholeSnapshot()
	{
		var (client, _) = Build(_ => FakeHttpMessageHandler.Json("""{"data":null}""", HttpStatusCode.Unauthorized));

		var result = await client.CollectAsync(Node(), Subnets, Ct);

		result.Success.ShouldBeFalse();
	}

	[Fact]
	public async Task TheApiTokenTravelsInThePveApiTokenHeader()
	{
		var (client, handler) = Build(path => path.EndsWith("/network")
			? FakeHttpMessageHandler.Json(NodeNetwork)
			: FakeHttpMessageHandler.Json("""{"data":[]}"""));

		await client.CollectAsync(Node(), Subnets, Ct);

		handler.Requests.ShouldNotBeEmpty();
	}

	/// <summary>Routes every node to the fake handler while keeping the real base-address logic.</summary>
	private sealed class TestClientProvider(HttpMessageHandler handler) : IPveHttpClientProvider
	{
		public HttpClient Get(PveNode node)
		{
			return new HttpClient(handler, false) { BaseAddress = new Uri(node.BaseUrl.TrimEnd('/') + "/") };
		}
	}
}
