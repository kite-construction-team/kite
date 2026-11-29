using System.Net.Sockets;
using System.Text;

namespace Kite.Server.Hosting;

/// <summary>
/// Minimal zero-dependency <c>sd_notify</c> helper for Linux <c>systemd</c> (<c>Type=notify</c>).
/// Sends datagrams to <c>$NOTIFY_SOCKET</c> when running under systemd; no-ops everywhere else.
/// </summary>
public static class SystemdNotifier
{
    public static bool NotifyReady() => TrySend("READY=1\n");

    public static bool NotifyStopping() => TrySend("STOPPING=1\n");

    internal static bool TrySend(string message)
    {
        string? socketPath = Environment.GetEnvironmentVariable("NOTIFY_SOCKET");
        if (string.IsNullOrWhiteSpace(socketPath))
        {
            return false;
        }

        try
        {
            // systemd uses leading '@' to denote Linux abstract Unix domain sockets
            string resolvedPath = socketPath.StartsWith('@')
                ? '\0' + socketPath[1..]
                : socketPath;

            using var socket = new Socket(AddressFamily.Unix, SocketType.Dgram, ProtocolType.Unspecified);
            var endPoint = new UnixDomainSocketEndPoint(resolvedPath);
            byte[] bytes = Encoding.UTF8.GetBytes(message);
            socket.SendTo(bytes, endPoint);
            return true;
        }
        catch
        {
            return false;
        }
    }
}
