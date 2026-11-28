using System.Collections.Frozen;
using ImageFacade.Backends;
using ImageFacade.Rendering;
using Sdcb.SimdCodecs;
using Sdcb.SimdCodecs.Abstractions;
using Sdcb.SimdCodecs.Jpeg;
using Sdcb.SimdCodecs.Webp;
using SdcbImageFormat = Sdcb.SimdCodecs.Abstractions.ImageFormat;
using SdcbPixelFormat = Sdcb.SimdCodecs.Abstractions.PixelFormat;

namespace ImageFacade.SdcbSimdCodecs;

/// <summary>
/// 软后端（一体化版）：绘制 / 文字 / 缩放 / 像素全部继承 <see cref="DrawingBackendBase"/>（核心光栅），
/// 编解码走 <c>Sdcb.SimdCodecs</c> 的聚合门面 <see cref="ImageCodecs"/>。
/// </summary>
/// <remarks>
/// <para>
/// 与 <c>ImageFacade.SdcbSimdCodecs</c> 里的 <c>SoftwareBackend</c> 同名、同命名空间，但**不需要注册**：
/// 那个包只带编解码抽象，得由使用方逐个 <c>RegisterCodec</c>；本包把聚合门面与全部格式程序集合进了
/// 同一个 dll，能力表在类型初始化时直接问 <see cref="ImageCodecs.IsDecodable"/> /
/// <see cref="ImageCodecs.IsEncodable"/>，聚合包支持什么这里就跟着支持什么
/// （PNG / JPEG / BMP / GIF / WebP / TIFF / ICO / QOI / PNM）。
/// </para>
/// <para>本文件只属于 <c>ImageFacade.SdcbSimdCodecsAio</c> 工程，不被其他工程链接。</para>
/// </remarks>
public sealed class SoftwareBackend : DrawingBackendBase
{
    /// <summary>门面枚举 ↔ 聚合包枚举的对照；没列在这里的格式（JPEG 2000 / JBIG2 等）门面没有对应成员。</summary>
    private static readonly (ImageFormat Facade, SdcbImageFormat Codec)[] s_formats =
    [
        (ImageFormat.Png, SdcbImageFormat.Png),
        (ImageFormat.Jpeg, SdcbImageFormat.Jpeg),
        (ImageFormat.Bmp, SdcbImageFormat.Bmp),
        (ImageFormat.Gif, SdcbImageFormat.Gif),
        (ImageFormat.WebP, SdcbImageFormat.Webp),
        (ImageFormat.Tiff, SdcbImageFormat.Tiff),
        (ImageFormat.Ico, SdcbImageFormat.Ico),
        (ImageFormat.Qoi, SdcbImageFormat.Qoi),
        (ImageFormat.Pnm, SdcbImageFormat.Pnm),
    ];

    private static readonly IReadOnlySet<ImageFormat> s_decodeFormats = BuildFormats(ImageCodecs.IsDecodable);

    private static readonly IReadOnlySet<ImageFormat> s_encodeFormats = BuildFormats(ImageCodecs.IsEncodable);

    public override string Name => "software";

    public override Version Version => typeof(SoftwareBackend).Assembly.GetName().Version ?? new Version(0, 1, 0);

    public override BackendCapabilities Capabilities =>
        BackendCapabilities.Resize
        | BackendCapabilities.DrawShapes
        | BackendCapabilities.DrawPoints
        | BackendCapabilities.DrawText
        | BackendCapabilities.DrawTextUnicode
        | BackendCapabilities.AlphaBlending
        | BackendCapabilities.Dash
        | BackendCapabilities.ExifOrientation
        | BackendCapabilities.LossyEncode
        | BackendCapabilities.AotCompatible;

    public override IReadOnlySet<ImageFormat> SupportedDecodeFormats => s_decodeFormats;

    public override IReadOnlySet<ImageFormat> SupportedEncodeFormats => s_encodeFormats;

    public override IFrame Decode(ReadOnlySpan<byte> data, in DecodeRequest request, out ImageMetadata metadata)
    {
        if (!ImageCodecs.TryReadInfo(data, out ImageInfo info))
        {
            throw new ImageBackendException(Name, "无法识别的图像格式。");
        }

        ImageFormat format = ToFacadeFormat(info.Format);
        if (!s_decodeFormats.Contains(format))
        {
            throw new FeatureNotSupportedException("Decode", Name);
        }

        // 方向只在请求要求自动摆正时才处理：交给聚合包做，省掉自己搬像素
        DecodeOptions? options = request.AutoOrient ? new DecodeOptions { ApplyOrientation = true } : null;
        (int width, int height) = options is null ? (info.Width, info.Height) : options.GetOutputSize(in info);

        int stride = checked(width * 4);
        int length = checked(stride * height);
        byte[] buffer = PixelBufferPool.Shared.Rent(length);
        try
        {
            Span<byte> pixels = buffer.AsSpan(0, length);
            if (!ImageCodecs.TryDecodeInto(data, pixels, stride, SdcbPixelFormat.Rgba32, options, CancellationToken.None))
            {
                throw new ImageBackendException(Name, $"解码失败：{format}。");
            }

            // 像素已按需摆正，但方向值仍然如实回报（与注册表那条路径一致）
            metadata = new ImageMetadata(format, width, height, (int)info.Orientation, info.Channels == 4);
            return Import(pixels, width, height);
        }
        finally
        {
            PixelBufferPool.Shared.Return(buffer);
        }
    }

    public override void Encode(IFrame frame, Stream destination, in EncodeRequest request)
    {
        ArgumentNullException.ThrowIfNull(destination);

        if (!s_encodeFormats.Contains(request.Format))
        {
            throw new FeatureNotSupportedException("Encode", Name);
        }

        int width = frame.Width;
        int height = frame.Height;
        int stride = checked(width * 4);
        int length = checked(stride * height);

        try
        {
            // 快路径：画布内部是预乘 Rgba32，全不透明时预乘值就等于直通值，可以直接把画布缓冲
            // 交给编码器，省掉"整块 memcpy 到池缓冲"这一趟。有半透明像素时必须逐像素反预乘，非拷不可。
            if (frame is RasterFrame raster
                && raster.Canvas.Stride == stride
                && request.AssumeOpaque != false
                && (request.AssumeOpaque == true || raster.Canvas.IsFullyOpaque()))
            {
                EncodeStraight(raster.Canvas.Buffer.AsSpan(0, length), width, height, stride, in request, destination);
                return;
            }

            byte[] buffer = PixelBufferPool.Shared.Rent(length);
            try
            {
                Span<byte> straight = buffer.AsSpan(0, length);

                // 门面查过 alpha 且确定全不透明时，把提示带下来，省掉对齐像素时的那次全图探测
                if (!TryCopyPixels(frame, straight, stride, request.AssumeOpaque))
                {
                    throw new ImageBackendException(Name, "导出像素失败，无法编码。");
                }

                EncodeStraight(straight, width, height, stride, in request, destination);
            }
            finally
            {
                PixelBufferPool.Shared.Return(buffer);
            }
        }
        catch (FeatureNotSupportedException)
        {
            throw;
        }
        catch (Exception ex) when (ex is InvalidOperationException or InvalidDataException or ArgumentException or IOException)
        {
            throw new ImageBackendException(Name, $"编码为 {request.Format} 失败。", ex);
        }
    }

    /// <summary>
    /// 直通 Rgba32 交给聚合门面编码：<paramref name="straight"/> 可能是画布缓冲本身（全不透明时的零拷贝），
    /// 也可能是池里租出来的临时缓冲（半透明图反预乘之后）。
    /// </summary>
    private void EncodeStraight(
        ReadOnlySpan<byte> straight,
        int width,
        int height,
        int stride,
        in EncodeRequest request,
        Stream destination)
        => ImageCodecs.Encode(
            straight,
            width,
            height,
            SdcbPixelFormat.Rgba32,
            ToCodecFormat(request.Format),
            destination,
            stride,
            CreateEncodeOptions(in request),
            metadata: null,
            CancellationToken.None);

    /// <summary>
    /// 有损格式把 <see cref="EncodeRequest.Quality"/> 带下去（门面已保证 1..100），其余格式用编码器默认参数。
    /// </summary>
    private static EncodeOptions? CreateEncodeOptions(in EncodeRequest request) => request.Format switch
    {
        ImageFormat.Jpeg => new JpegEncodeOptions { Quality = request.Quality },
        ImageFormat.WebP => new WebpLossyEncodeOptions { Quality = request.Quality },
        _ => null,
    };

    private IFrame Import(ReadOnlySpan<byte> pixels, int width, int height)
    {
        IFrame frame = Create(width, height, background: null);
        try
        {
            ImportPixels(frame, pixels, width * 4);
            return frame;
        }
        catch
        {
            frame.Dispose();
            throw;
        }
    }

    private static IReadOnlySet<ImageFormat> BuildFormats(Func<SdcbImageFormat, bool> supported)
    {
        var formats = new HashSet<ImageFormat>();
        foreach ((ImageFormat facade, SdcbImageFormat codec) in s_formats)
        {
            if (supported(codec))
            {
                formats.Add(facade);
            }
        }

        return formats.ToFrozenSet();
    }

    private static ImageFormat ToFacadeFormat(SdcbImageFormat format)
    {
        foreach ((ImageFormat facade, SdcbImageFormat codec) in s_formats)
        {
            if (codec == format)
            {
                return facade;
            }
        }

        return ImageFormat.Unknown;
    }

    private static SdcbImageFormat ToCodecFormat(ImageFormat format)
    {
        foreach ((ImageFormat facade, SdcbImageFormat codec) in s_formats)
        {
            if (facade == format)
            {
                return codec;
            }
        }

        throw new FeatureNotSupportedException("Encode", "software");
    }
}
