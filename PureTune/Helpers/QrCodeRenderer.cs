using System.IO;
using System.Windows.Media.Imaging;
using QRCoder;

namespace CloudLitePlayer.Helpers;

/// <summary>二维码渲染：把文本编码成 PNG，再转成已 Freeze 的 BitmapImage。</summary>
public static class QrCodeRenderer
{
    public static BitmapImage FromText(string content)
    {
        using var generator = new QRCodeGenerator();
        using var data = generator.CreateQrCode(content, QRCodeGenerator.ECCLevel.M);
        var png = new PngByteQRCode(data).GetGraphic(8);
        return FromBytes(png);
    }

    public static BitmapImage FromBytes(byte[] png)
    {
        var bmp = new BitmapImage();
        using var ms = new MemoryStream(png);
        bmp.BeginInit();
        bmp.CacheOption = BitmapCacheOption.OnLoad;
        bmp.StreamSource = ms;
        bmp.EndInit();
        bmp.Freeze();
        return bmp;
    }
}