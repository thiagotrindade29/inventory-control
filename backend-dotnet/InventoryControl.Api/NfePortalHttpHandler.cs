using System.Net;
using System.Net.Sockets;
using InventoryControl.Application.Services;

namespace InventoryControl.Api;

internal static class NfePortalHttpHandler
{
    public static SocketsHttpHandler Create() => new()
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        UseProxy = false,
        ConnectCallback = ConnectToPublicPortalAsync
    };

    private static async ValueTask<Stream> ConnectToPublicPortalAsync(
        SocketsHttpConnectionContext context,
        CancellationToken cancellationToken)
    {
        var host = context.DnsEndPoint.Host.TrimEnd('.');
        if (!NfePortalCatalog.IsApprovedHost(host))
            throw new HttpRequestException("O domínio não pertence a um portal de consulta autorizado.");

        var addresses = await Dns.GetHostAddressesAsync(host, cancellationToken);
        var publicAddress = addresses.FirstOrDefault(NfePortalCatalog.IsPublicAddress);
        if (publicAddress is null)
            throw new HttpRequestException("O portal resolveu para um endereço de rede não permitido.");

        var socket = new Socket(publicAddress.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
        try
        {
            await socket.ConnectAsync(new IPEndPoint(publicAddress, context.DnsEndPoint.Port), cancellationToken);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }
}
