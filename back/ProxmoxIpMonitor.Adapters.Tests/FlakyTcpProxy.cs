using System.Net;
using System.Net.Sockets;
using System.Text;

namespace ProxmoxIpMonitor.Adapters.Tests;

/// <summary>
///     Sits between a client and MongoDB and stops answering without ever closing a connection: what a
///     client sees when the machine at the other end loses its power.
/// </summary>
public sealed class FlakyTcpProxy : IAsyncDisposable
{
	private readonly List<Connection> _connections = [];
	private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
	private readonly CancellationTokenSource _stopped = new();
	private readonly string _targetHost;
	private readonly int _targetPort;
	private string? _mutedCommand;

	public FlakyTcpProxy(string targetHost, int targetPort)
	{
		_targetHost = targetHost;
		_targetPort = targetPort;
		_listener.Start();
		_ = AcceptAsync();
	}

	public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

	/// <summary>Connections already open go silent for good; new ones work, as towards the next primary.</summary>
	public void FreezeOpenConnections()
	{
		lock (_connections)
		{
			foreach (var connection in _connections) connection.Frozen = true;
		}
	}

	/// <summary>The next <paramref name="command" /> reaches MongoDB, but its reply never comes back.</summary>
	public void LoseTheNextReplyTo(string command)
	{
		// BSON element of type string: the command name comes first, with the collection as its value.
		_mutedCommand = $"\u0002{command}\0";
	}

	public async ValueTask DisposeAsync()
	{
		await _stopped.CancelAsync();
		_listener.Stop();
	}

	private async Task AcceptAsync()
	{
		try
		{
			while (true)
			{
				var client = await _listener.AcceptTcpClientAsync(_stopped.Token);
				_ = ServeAsync(client);
			}
		}
		catch (Exception) when (_stopped.IsCancellationRequested)
		{
			// The test is over.
		}
	}

	private async Task ServeAsync(TcpClient client)
	{
		using var _ = client;
		using var server = new TcpClient();
		var connection = new Connection();
		lock (_connections)
		{
			_connections.Add(connection);
		}

		try
		{
			await server.ConnectAsync(_targetHost, _targetPort, _stopped.Token);
			await Task.WhenAny(
				PumpAsync(client.GetStream(), server.GetStream(), connection, true),
				PumpAsync(server.GetStream(), client.GetStream(), connection, false));
		}
		catch (Exception e) when (e is IOException or SocketException or OperationCanceledException)
		{
			// Either side went away: nothing left to forward.
		}
	}

	private async Task PumpAsync(NetworkStream from, NetworkStream to, Connection connection, bool isRequest)
	{
		var buffer = new byte[64 * 1024];
		int read;
		while ((read = await from.ReadAsync(buffer, _stopped.Token)) > 0)
		{
			if (connection.Frozen) continue;

			if (isRequest && _mutedCommand is { } command && Encoding.Latin1.GetString(buffer, 0, read).Contains(command, StringComparison.Ordinal))
			{
				_mutedCommand = null;
				connection.Muted = true;
			}

			if (!isRequest && connection.Muted) continue;
			await to.WriteAsync(buffer.AsMemory(0, read), _stopped.Token);
		}
	}

	private sealed class Connection
	{
		public volatile bool Frozen;
		public volatile bool Muted;
	}
}
