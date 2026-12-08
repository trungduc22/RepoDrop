using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using Net.Codecrete.QrCodeGenerator;

namespace RepoDrop.Core.Network;

public static class NetworkDiscovery
{
    private static readonly string[] IgnoredAdapterTokens =
    [
        "wsl", "vethernet", "hyper-v", "virtualbox", "vmware", "docker", "tailscale", "zerotier", "loopback", "bluetooth"
    ];

    public static string GetPreferredLanIp()
    {
        var candidates = new List<(int Score, string Ip)>();

        foreach (NetworkInterface ni in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (ni.OperationalStatus != OperationalStatus.Up)
                continue;
            if (ni.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel)
                continue;

            string desc = $"{ni.Name} {ni.Description}".ToLowerInvariant();
            if (IgnoredAdapterTokens.Any(tok => desc.Contains(tok, StringComparison.Ordinal)))
                continue;

            var props = ni.GetIPProperties();
            bool hasGateway = props.GatewayAddresses.Any(g =>
                g.Address.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(g.Address));

            foreach (UnicastIPAddressInformation uni in props.UnicastAddresses)
            {
                if (uni.Address.AddressFamily != AddressFamily.InterNetwork)
                    continue;

                byte[] b = uni.Address.GetAddressBytes();
                if (b[0] == 127 || (b[0] == 169 && b[1] == 254))
                    continue;

                int score = 0;
                if (hasGateway)
                    score += 50;
                if (ni.NetworkInterfaceType == NetworkInterfaceType.Wireless80211)
                    score += 20;
                else if (ni.NetworkInterfaceType == NetworkInterfaceType.Ethernet)
                    score += 18;

                if (b[0] == 192 && b[1] == 168)
                    score += 15;
                else if (b[0] == 10)
                    score += 12;
                else if (b[0] == 172 && b[1] >= 16 && b[1] <= 31)
                    score += 10;

                candidates.Add((score, uni.Address.ToString()));
            }
        }

        return candidates
            .OrderByDescending(c => c.Score)
            .Select(c => c.Ip)
            .FirstOrDefault() ?? "127.0.0.1";
    }
}

public static class QrRenderer
{
    public static string RenderTerminal(string payload, int border = 1)
    {
        var qr = QrCode.EncodeText(payload, QrCode.Ecc.Low);
        int size = qr.Size;
        var sb = new StringBuilder();

        for (int y = -border; y < size + border; y += 2)
        {
            for (int x = -border; x < size + border; x++)
            {
                bool top = IsDark(x, y);
                bool bottom = y + 1 < size + border && IsDark(x, y + 1);
                sb.Append((top, bottom) switch
                {
                    (true, true) => '█',
                    (true, false) => '▀',
                    (false, true) => '▄',
                    _ => ' '
                });
            }
            sb.AppendLine();
        }

        return sb.ToString();

        bool IsDark(int x, int y)
            => x >= 0 && y >= 0 && x < size && y < size && qr.GetModule(x, y);
    }

    /// <summary>
    /// Generates an uncompressed 24-bit BGR BMP byte array for crisp WinUI BitmapImage display without GDI+.
    /// </summary>
    public static byte[] RenderBmpBytes(string payload, int scale = 8, int border = 2)
    {
        var qr = QrCode.EncodeText(payload, QrCode.Ecc.Low);
        int dim = (qr.Size + border * 2) * scale;
        int stride = ((dim * 3 + 3) / 4) * 4;
        int pixelBytes = stride * dim;
        int totalBytes = 54 + pixelBytes;
        byte[] bmp = new byte[totalBytes];

        // BITMAPFILEHEADER (14 bytes)
        bmp[0] = (byte)'B';
        bmp[1] = (byte)'M';
        BitConverter.TryWriteBytes(bmp.AsSpan(2, 4), totalBytes);
        BitConverter.TryWriteBytes(bmp.AsSpan(10, 4), 54);

        // BITMAPINFOHEADER (40 bytes)
        BitConverter.TryWriteBytes(bmp.AsSpan(14, 4), 40);
        BitConverter.TryWriteBytes(bmp.AsSpan(18, 4), dim);
        BitConverter.TryWriteBytes(bmp.AsSpan(22, 4), dim); // bottom-up
        BitConverter.TryWriteBytes(bmp.AsSpan(26, 2), (short)1);
        BitConverter.TryWriteBytes(bmp.AsSpan(28, 2), (short)24);
        BitConverter.TryWriteBytes(bmp.AsSpan(34, 4), pixelBytes);

        for (int py = 0; py < dim; py++)
        {
            int qrY = (dim - 1 - py) / scale - border;
            int rowStart = 54 + py * stride;

            for (int px = 0; px < dim; px++)
            {
                int qrX = px / scale - border;
                bool dark = qrX >= 0 && qrY >= 0 && qrX < qr.Size && qrY < qr.Size && qr.GetModule(qrX, qrY);
                byte val = dark ? (byte)0x14 : (byte)0xFF;
                int idx = rowStart + px * 3;
                bmp[idx] = val;
                bmp[idx + 1] = val;
                bmp[idx + 2] = val;
            }
        }

        return bmp;
    }
}
