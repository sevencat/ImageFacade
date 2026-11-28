using System.Buffers;
using System.Collections.Concurrent;
using System.Collections.Frozen;
using ImageFacade.Backends;
using ImageFacade.Rendering;
using Sdcb.SimdCodecs.Abstractions;
using SdcbImageFormat = Sdcb.SimdCodecs.Abstractions.ImageFormat;
using SdcbImageMetadata = Sdcb.SimdCodecs.Abstractions.ImageMetadata;
using SdcbPixelFormat = Sdcb.SimdCodecs.Abstractions.PixelFormat;

namespace ImageFacade.Backends;

/// <summary>
/// 只负责"加载 / 保存"的后端基类：编解码**只依赖 <c>Sdcb.SimdCodecs.Abstractions</c>** 的抽象
/// （<see cref="ImageDecoderRegistration"/> / <see cref="ImageEncoderRegistration"/>），不引用任何
/// 具体格式包、也不引用 <c>Sdcb.SimdCodecs</c> 聚合门面。具体格式由 <see cref="RegisterCodec"/> 注册。
/// </summary>
/// <remarks>
/// <para>
/// 所有后端共用的编解码语义都在这里，绘制 / 像素 / Resize 的默认实现来自 <see cref="DrawingBackendBase"/>，
/// 派生类只需要决定编解码策略（本类就是"进程级注册表"这一种）。
/// </para>
/// <para>
/// 本程序集<b>不自带任何编解码器</b>：使用方按需引一个 <c>Sdcb.SimdCodecs.Xxx</c> 包
/// （Png / Jpeg / Bmp / Gif / Webp / Tiff / Ico / Qoi / Pnm / Jpeg2000 / Jbig2，HEIF 需评估专利），
/// 在启动阶段调用一次 <see cref="RegisterCodec"/>（或只注册解码 / 只注册编码）即可，基类不需要改。
/// 没注册的格式不会出现在 <see cref="SupportedDecodeFormats"/> / <see cref="SupportedEncodeFormats"/> 里，
/// 调用时抛 <see cref="FeatureNotSupportedException"/>。
/// </para>
/// </remarks>
public abstract class ImageBackendBase : DrawingBackendBase
{
    private static readonly ConcurrentDictionary<ImageFormat, ImageDecoderRegistration> s_decoders = new();
    private static readonly ConcurrentDictionary<ImageFormat, EncoderEntry> s_encoders = new();
    private static readonly object s_sync = new();

    private static IReadOnlySet<ImageFormat> s_decodeFormats = FrozenSet<ImageFormat>.Empty;
    private static IReadOnlySet<ImageFormat> s_encodeFormats = FrozenSet<ImageFormat>.Empty;

    // ---- 编解码注册 ----

    /// <summary>
    /// 注册一个格式的解码器与编码器。注册是**进程级静态**的，注册一次即可；
    /// 可在任意线程调用，建议在启动阶段（<c>[ModuleInitializer]</c> 或 <c>Main</c> 开头）完成。
    /// </summary>
    /// <param name="format">门面格式。</param>
    /// <param name="decoder">Abstractions 的解码器注册（来自具体格式包，如 <c>PngImageDecoder.Registration</c>）。</param>
    /// <param name="encoder">Abstractions 的编码器注册。</param>
    /// <param name="encodeOptions">
    /// 把门面的 <see cref="EncodeRequest"/> 映射成具体格式的 <see cref="EncodeOptions"/>；
    /// 返回 null 表示用该格式的默认选项。基类不引用任何格式的 options 类型，所以这个工厂由注册方提供。
    /// </param>
    public static void RegisterCodec(
        ImageFormat format,
        ImageDecoderRegistration decoder,
        ImageEncoderRegistration encoder,
        Func<EncodeRequest, EncodeOptions?>? encodeOptions = null)
    {
        ArgumentNullException.ThrowIfNull(decoder);
        ArgumentNullException.ThrowIfNull(encoder);

        s_decoders[format] = decoder;
        s_encoders[format] = new EncoderEntry(encoder, encodeOptions);
        RefreshFormats();
    }

    /// <summary>只注册解码器（编码仍不支持该格式）。</summary>
    public static void RegisterDecoder(ImageFormat format, ImageDecoderRegistration decoder)
    {
        ArgumentNullException.ThrowIfNull(decoder);
        s_decoders[format] = decoder;
        RefreshFormats();
    }

    /// <summary>只注册编码器（解码仍不支持该格式）。</summary>
    public static void RegisterEncoder(
        ImageFormat format,
        ImageEncoderRegistration encoder,
        Func<EncodeRequest, EncodeOptions?>? encodeOptions = null)
    {
        ArgumentNullException.ThrowIfNull(encoder);
        s_encoders[format] = new EncoderEntry(encoder, encodeOptions);
        RefreshFormats();
    }

    /// <summary>清空全部注册（主要给测试用：验证"没注册就抛"）。清空后需要重新注册。</summary>
    public static void ClearCodecs()
    {
        s_decoders.Clear();
        s_encoders.Clear();
        RefreshFormats();
    }

    public override IReadOnlySet<ImageFormat> SupportedDecodeFormats => s_decodeFormats;

    public override IReadOnlySet<ImageFormat> SupportedEncodeFormats => s_encodeFormats;

    // ---- 编解码：进程级注册表（使用方按需接入 Sdcb.SimdCodecs.Xxx 格式包）----

    public override IFrame Decode(ReadOnlySpan<byte> data, in DecodeRequest request, out ImageMetadata metadata)
    {
        ImageDecoderRegistration codec = FindDecoder(data)
            ?? throw new FeatureNotSupportedException("Decode", Name);

        if (!codec.TryReadInfo(data, out ImageInfo info))
        {
            throw new ImageBackendException(Name, "读取图像头失败：数据不完整或已损坏。");
        }

        if (codec.TryDecodeInto is not { } decodeInto)
        {
            throw new ImageBackendException(Name, $"解码器 {info.Format} 不支持直写目标缓冲。");
        }

        int width = info.Width;
        int height = info.Height;
        int stride = width * 4;
        byte[] buffer = PixelBufferPool.Shared.Rent(checked(stride * height));
        try
        {
            Span<byte> pixels = buffer.AsSpan(0, stride * height);
            if (!decodeInto(data, pixels, stride, SdcbPixelFormat.Rgba32, null, default))
            {
                throw new ImageBackendException(Name, $"解码失败：{info.Format}。");
            }

            int orientation = (int)info.Orientation;
            if (request.AutoOrient && orientation is > 1 and <= 8)
            {
                byte[] rotated = PixelTransforms.ApplyOrientation(pixels, width, height, orientation, out int rotatedWidth, out int rotatedHeight);
                IFrame oriented = Import(rotated, rotatedWidth, rotatedHeight);
                metadata = new ImageMetadata(
                    MapFormat(info.Format),
                    rotatedWidth,
                    rotatedHeight,
                    orientation,
                    hasAlpha: info.Channels == 4);
                return oriented;
            }

            IFrame frame = Import(pixels, width, height);
            metadata = new ImageMetadata(MapFormat(info.Format), width, height, orientation, hasAlpha: info.Channels == 4);
            return frame;
        }
        finally
        {
            PixelBufferPool.Shared.Return(buffer);
        }
    }

    public override void Encode(IFrame frame, Stream destination, in EncodeRequest request)
    {
        ArgumentNullException.ThrowIfNull(destination);

        if (!s_encoders.TryGetValue(request.Format, out EncoderEntry entry))
        {
            throw new FeatureNotSupportedException("Encode", Name);
        }

        int width = frame.Width;
        int height = frame.Height;
        int stride = width * 4;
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
                EncodeWith(entry, raster.Canvas.Buffer.AsSpan(0, length), width, height, stride, in request, destination);
                return;
            }

            byte[] pixels = PixelBufferPool.Shared.Rent(length);
            try
            {
                Span<byte> straight = pixels.AsSpan(0, length);

                // 门面查过 alpha 且确定全不透明时，把提示带下来，省掉对齐像素时的那次全图探测
                if (!TryCopyPixels(frame, straight, stride, request.AssumeOpaque))
                {
                    throw new ImageBackendException(Name, "导出像素失败，无法编码。");
                }

                EncodeWith(entry, straight, width, height, stride, in request, destination);
            }
            finally
            {
                PixelBufferPool.Shared.Return(pixels);
            }
        }
        catch (FeatureNotSupportedException)
        {
            throw;
        }
        catch (Exception ex) when (ex is InvalidOperationException or InvalidDataException or ArgumentException)
        {
            throw new ImageBackendException(Name, $"编码为 {request.Format} 失败。", ex);
        }
    }

    /// <summary>
    /// 用 Abstractions 的编码会话写出一帧：<c>Create → AddFrame → WriteRows → Commit</c>。
    /// 只依赖抽象，具体格式的 writer 不需要出现在这里。
    /// </summary>
    private void EncodeWith(
        EncoderEntry entry,
        ReadOnlySpan<byte> straight,
        int width,
        int height,
        int stride,
        in EncodeRequest request,
        Stream destination)
    {
        // 初值给保守量：PNG 常常要扩容，JPEG 用不到 width*height，按整图预分配在 4K 上等于白占 8 MB
        var writer = new ArrayBufferWriter<byte>(64 * 1024);
        IImageEncoderSession session = entry.Registration.Create(writer, entry.OptionsFactory?.Invoke(request));
        IImageFrameEncoder frame = session.AddFrame(
            width,
            height,
            SdcbPixelFormat.Rgba32,
            ColorEncoding.AssumedSrgb,
            SdcbImageMetadata.Empty,
            duration: null);

        frame.WriteRows(straight, height, stride, CancellationToken.None);
        session.Commit(CancellationToken.None);

        destination.Write(writer.WrittenSpan);
    }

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

    private static ImageDecoderRegistration? FindDecoder(ReadOnlySpan<byte> data)
    {
        foreach (KeyValuePair<ImageFormat, ImageDecoderRegistration> pair in s_decoders)
        {
            if (pair.Value.CanDecode(data))
            {
                return pair.Value;
            }
        }

        return null;
    }

    private static void RefreshFormats()
    {
        lock (s_sync)
        {
            s_decodeFormats = s_decoders.Keys.ToFrozenSet();
            s_encodeFormats = s_encoders.Keys.ToFrozenSet();
        }
    }

    private static ImageFormat MapFormat(SdcbImageFormat format) => format switch
    {
        SdcbImageFormat.Png => ImageFormat.Png,
        SdcbImageFormat.Jpeg => ImageFormat.Jpeg,
        SdcbImageFormat.Bmp => ImageFormat.Bmp,
        SdcbImageFormat.Gif => ImageFormat.Gif,
        SdcbImageFormat.Webp => ImageFormat.WebP,
        SdcbImageFormat.Tiff => ImageFormat.Tiff,
        SdcbImageFormat.Ico => ImageFormat.Ico,
        SdcbImageFormat.Qoi => ImageFormat.Qoi,
        SdcbImageFormat.Pnm => ImageFormat.Pnm,
        _ => ImageFormat.Unknown,
    };

    private readonly record struct EncoderEntry(
        ImageEncoderRegistration Registration,
        Func<EncodeRequest, EncodeOptions?>? OptionsFactory);
}
