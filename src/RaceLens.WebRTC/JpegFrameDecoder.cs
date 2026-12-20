using System;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Threading.Tasks;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

namespace RaceLens.WebRTC;

/// <summary>
/// 手机端推上来的 JPEG 帧走 WIC 解码成 BGRA8。
/// 这里只做像素解码，不涉及 UI；结果进 FrameBus 由 UI 线程取走。
/// </summary>
public static class JpegFrameDecoder
{
    public sealed record Decoded(int Width, int Height, byte[] Bgra);

    public static async Task<Decoded?> DecodeAsync(byte[] jpeg)
    {
        if (jpeg.Length < 16) return null;

        using var stream = new InMemoryRandomAccessStream();
        await stream.WriteAsync(jpeg.AsBuffer());
        stream.Seek(0);

        var decoder = await BitmapDecoder.CreateAsync(stream);
        if (decoder.FrameCount == 0) return null;

        var provider = await decoder.GetPixelDataAsync(
            BitmapPixelFormat.Bgra8,
            BitmapAlphaMode.Ignore,
            new BitmapTransform(),
            ExifOrientationMode.IgnoreExifOrientation,
            ColorManagementMode.DoNotColorManage);

        var pixels = provider.DetachPixelData();
        int w = (int)decoder.PixelWidth;
        int h = (int)decoder.PixelHeight;
        if (pixels.Length < w * h * 4) return null;

        return new Decoded(w, h, pixels);
    }
}
