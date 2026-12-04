using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Windows.Media.Imaging;
using QRCoder;

namespace IPhoneMirror.App.Services;

/// <summary>
/// 网页共享的地址发现与二维码渲染。
/// 二维码走 PngByteQRCode（纯托管编码，不经过 GDI+），
/// 因此在单文件自包含发布里也不会缺 DLL。
/// </summary>
internal static class ShareLinkQrCode
{
    /// <summary>把分享链接渲染成可直接绑定到 Image 的位图。</summary>
    internal static BitmapSource? Create(string text, int pixelsPerModule = 8)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        try
        {
            using var generator = new QRCodeGenerator();
            using var data = generator.CreateQrCode(text.Trim(),
                QRCodeGenerator.ECCLevel.M, forceUtf8: false, utf8BOM: false,
                eciMode: QRCodeGenerator.EciMode.Default, requestedVersion: -1);
            var png = new PngByteQRCode(data).GetGraphic(pixelsPerModule);
            var image = new BitmapImage();
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.StreamSource = new MemoryStream(png);
            image.EndInit();
            image.Freeze();
            return image;
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>
    /// 列出可用于局域网访问的 IPv4 地址：物理/无线网卡优先，
    /// 跳过回环、虚拟网卡与未连接接口。
    /// </summary>
    internal static IReadOnlyList<string> LanAddresses()
    {
        var physical = new List<string>();
        var virtualOnes = new List<string>();
        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up) continue;
                if (nic.NetworkInterfaceType is NetworkInterfaceType.Loopback
                    or NetworkInterfaceType.Tunnel) continue;
                var properties = nic.GetIPProperties();
                foreach (var unicast in properties.UnicastAddresses)
                {
                    if (unicast.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                    var address = unicast.Address.ToString();
                    if (address.StartsWith("169.254.", StringComparison.Ordinal)) continue;
                    if (IPAddress.IsLoopback(unicast.Address)) continue;
                    var isVirtual = nic.NetworkInterfaceType == NetworkInterfaceType.GenericModem ||
                        nic.Description.Contains("Virtual", StringComparison.OrdinalIgnoreCase) ||
                        nic.Description.Contains("VMware", StringComparison.OrdinalIgnoreCase) ||
                        nic.Description.Contains("Hyper-V", StringComparison.OrdinalIgnoreCase) ||
                        nic.Description.Contains("Loopback", StringComparison.OrdinalIgnoreCase) ||
                        nic.Name.Contains("vEthernet", StringComparison.OrdinalIgnoreCase);
                    if (isVirtual) virtualOnes.Add(address);
                    else physical.Add(address);
                }
            }
        }
        catch (Exception)
        {
        }
        return physical.Concat(virtualOnes).Distinct().ToList();
    }
}
