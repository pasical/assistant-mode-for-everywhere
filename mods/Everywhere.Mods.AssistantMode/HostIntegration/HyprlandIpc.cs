using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace Everywhere.Mods.AssistantMode.HostIntegration;

/// <summary>
/// Talks to the Hyprland instance the host runs in, for what assistant mode needs that the host does not expose: the
/// outputs' reserved zones, switching the expanded chat window between floating and tiled, and the pointer.
/// </summary>
/// <remarks>
/// <para>
/// Host integration #4, #5 and #7 (see HostIntegration.md). The host has an equivalent connection in its Linux backend,
/// which mods cannot reference; this client follows the same protocol and the same rules: the instance is taken from
/// <c>HYPRLAND_INSTANCE_SIGNATURE</c> and never guessed, and every request is bounded by a deadline.
/// </para>
/// <para>
/// Requests are independent socket connections and may run on any thread. Event listening keeps one connection to
/// the event socket open until canceled.
/// </para>
/// </remarks>
public sealed class HyprlandIpc
{
    private static readonly TimeSpan RequestDeadline = TimeSpan.FromSeconds(2);
    private const int MaximumReplyLength = 4 * 1024 * 1024;

    private readonly string _requestSocketPath;
    private readonly string _eventSocketPath;

    private HyprlandIpc(string instanceDirectory)
    {
        _requestSocketPath = Path.Combine(instanceDirectory, ".socket.sock");
        _eventSocketPath = Path.Combine(instanceDirectory, ".socket2.sock");
    }

    /// <summary>
    /// Connects to the Hyprland session the process was started from, or returns <see langword="null"/> outside
    /// Hyprland.
    /// </summary>
    public static HyprlandIpc? TryCreate()
    {
        if (!OperatingSystem.IsLinux()) return null;

        var instance = Environment.GetEnvironmentVariable("HYPRLAND_INSTANCE_SIGNATURE");
        var runtimeDirectory = Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR");
        if (string.IsNullOrEmpty(instance) || string.IsNullOrEmpty(runtimeDirectory) || instance.IndexOfAny(['/', '\\']) >= 0) return null;

        var instanceDirectory = Path.Combine(runtimeDirectory, "hypr", instance);
        return File.Exists(Path.Combine(instanceDirectory, ".socket.sock")) ? new HyprlandIpc(instanceDirectory) : null;
    }

    /// <summary>
    /// Reads one JSON observation, such as <c>monitors</c> or <c>clients</c>.
    /// </summary>
    public async Task<JsonDocument> ReadAsync(string command, CancellationToken cancellationToken)
    {
        var reply = await RequestAsync("j/" + command, cancellationToken).ConfigureAwait(false);
        return JsonDocument.Parse(reply);
    }

    /// <summary>
    /// Runs one Lua operation and checks the compositor's acknowledgement.
    /// </summary>
    /// <exception cref="InvalidOperationException">The compositor rejected the operation.</exception>
    public async Task ExecuteLuaAsync(string script, CancellationToken cancellationToken)
    {
        var reply = (await RequestAsync("/eval " + script, cancellationToken).ConfigureAwait(false)).Trim();
        if (reply != "ok") throw new InvalidOperationException("Hyprland rejected the operation: " + reply);
    }

    /// <summary>
    /// Delivers every compositor event line, such as <c>openlayer&gt;&gt;bar</c>, until canceled or the
    /// compositor closes the event socket.
    /// </summary>
    public async Task ListenAsync(Action<string> handleEvent, CancellationToken cancellationToken)
    {
        using var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        await socket.ConnectAsync(new UnixDomainSocketEndPoint(_eventSocketPath), cancellationToken).ConfigureAwait(false);
        await using var stream = new NetworkStream(socket, ownsSocket: false);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        while (await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false) is { } line)
        {
            handleEvent(line);
        }
    }

    private async Task<string> RequestAsync(string request, CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(RequestDeadline);
        using var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        await socket.ConnectAsync(new UnixDomainSocketEndPoint(_requestSocketPath), deadline.Token).ConfigureAwait(false);
        var bytes = Encoding.UTF8.GetBytes(request);
        var sent = 0;
        while (sent < bytes.Length)
        {
            sent += await socket.SendAsync(bytes.AsMemory(sent), SocketFlags.None, deadline.Token).ConfigureAwait(false);
        }

        using var reply = new MemoryStream();
        var buffer = new byte[16384];
        while (await socket.ReceiveAsync(buffer, SocketFlags.None, deadline.Token).ConfigureAwait(false) is var count and > 0)
        {
            if (reply.Length + count > MaximumReplyLength) throw new InvalidDataException("Hyprland reply exceeded its limit.");

            reply.Write(buffer, 0, count);
        }

        return Encoding.UTF8.GetString(reply.GetBuffer(), 0, (int)reply.Length);
    }
}
