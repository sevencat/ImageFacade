using ImageFacade.Rendering;

namespace ImageFacade.Backends;

/// <summary>
/// 只管绘制 / 文字 / 缩放 / 像素的后端基类：默认实现全部转发给核心光栅，
/// 派生类只需要决定"编解码怎么走"。
/// </summary>
/// <remarks>
/// <para>
/// 拆成两层是为了让"编解码策略"能各走各的：<c>ImageBackendBase</c> 在本类之上加了
/// 进程级 codec 注册表（<c>Sdcb.SimdCodecs.Xxx</c> 格式包按需接入）；
/// <c>ImageFacade.SdcbSimdCodecsAio</c> 的软后端直接继承本类，编解码走 <c>Sdcb.SimdCodecs</c>
/// 的聚合门面 <c>ImageCodecs</c>，**不需要任何注册**。
/// </para>
/// <para>本文件同时被 <c>ImageFacade.SdcbSimdCodecsAio</c> 链接编译，改动要兼顾两个工程。</para>
/// </remarks>
public abstract class DrawingBackendBase : IImageBackend
{
    /// <summary>绘制 / 像素读写的默认实现（核心光栅）；派生类可逐个覆盖。</summary>
    private readonly RasterBackend _raster = new();

    public abstract string Name { get; }

    public abstract Version Version { get; }

    public abstract BackendCapabilities Capabilities { get; }

    public abstract IReadOnlySet<ImageFormat> SupportedDecodeFormats { get; }

    public abstract IReadOnlySet<ImageFormat> SupportedEncodeFormats { get; }

    // ---- 编解码：交给派生类决定（注册表 / 聚合门面 / 三方库）----

    public abstract IFrame Decode(ReadOnlySpan<byte> data, in DecodeRequest request, out ImageMetadata metadata);

    public abstract void Encode(IFrame frame, Stream destination, in EncodeRequest request);

    // ---- 绘制 / 像素：默认转发给核心光栅 ----

    public virtual IFrame Create(int width, int height, Rgba32? background)
        => _raster.Create(width, height, background);

    public virtual IFrame Clone(IFrame frame) => _raster.Clone(frame);

    public virtual void Clear(IFrame frame, Rgba32 color) => _raster.Clear(frame, color);

    public virtual bool TryGetPixel(IFrame frame, int x, int y, out Rgba32 color)
        => _raster.TryGetPixel(frame, x, y, out color);

    public virtual bool TryCopyPixels(IFrame frame, Span<byte> destination, int destinationStride)
        => _raster.TryCopyPixels(frame, destination, destinationStride);

    /// <summary>
    /// 带 alpha 提示的导出：<paramref name="assumeOpaque"/> 为 <c>true</c> 时调用方**保证**整图 alpha 全是 255。
    /// </summary>
    /// <remarks>
    /// 默认实现直接忽略这个提示（多一次探测，结果一定正确）；能省掉"顺手判一下有没有透明"的实现
    /// 才覆盖它（软后端会把提示转给 <c>Canvas.CopyToStraight</c>，省掉那次全图扫描）。
    /// 提示只有 <see cref="EncodeRequest.AssumeOpaque"/> 一个来源，其他地方一律传 <c>null</c>。
    /// </remarks>
    public virtual bool TryCopyPixels(IFrame frame, Span<byte> destination, int destinationStride, bool? assumeOpaque)
        => _raster.TryCopyPixels(frame, destination, destinationStride, assumeOpaque);

    public virtual void ImportPixels(IFrame frame, ReadOnlySpan<byte> source, int sourceStride)
        => _raster.ImportPixels(frame, source, sourceStride);

    // ---- 默认不支持，按需覆盖 ----

    /// <summary>
    /// 默认转发核心光栅：直接看自己帧内存判断有没有透明，省掉门面那次导出。
    /// 用自定义帧类型（覆盖了 <see cref="Create"/>）的派生类必须一并覆盖它。
    /// </summary>
    public virtual bool TryGetTransparency(IFrame frame, out bool hasTransparency)
        => _raster.TryGetTransparency(frame, out hasTransparency);

    public virtual bool TryWrapPixels(IntPtr pixels, int width, int height, int stride, bool ownsMemory, out IFrame frame)
        => _raster.TryWrapPixels(pixels, width, height, stride, ownsMemory, out frame);

    public virtual bool TryResize(IFrame frame, in ResizeRequest request, out IFrame result)
        => _raster.TryResize(frame, in request, out result);

    public virtual bool TryDrawFrame(IFrame destination, IFrame source, PointF offset)
        => _raster.TryDrawFrame(destination, source, offset);

    public virtual bool TryDrawPoint(IFrame frame, in PointSpec spec) => _raster.TryDrawPoint(frame, in spec);

    public virtual bool TryDrawLine(IFrame frame, in LineSpec spec) => _raster.TryDrawLine(frame, in spec);

    public virtual bool TryDrawPolyline(IFrame frame, in PolylineSpec spec) => _raster.TryDrawPolyline(frame, in spec);

    public virtual bool TryDrawRectangle(IFrame frame, in StrokedRectSpec spec) => _raster.TryDrawRectangle(frame, in spec);

    public virtual bool TryFillRectangle(IFrame frame, in FilledRectSpec spec) => _raster.TryFillRectangle(frame, in spec);

    public virtual bool TryDrawEllipse(IFrame frame, in StrokedEllipseSpec spec) => _raster.TryDrawEllipse(frame, in spec);

    public virtual bool TryFillEllipse(IFrame frame, in FilledEllipseSpec spec) => _raster.TryFillEllipse(frame, in spec);

    public virtual bool TryFillPolygon(IFrame frame, in PolygonSpec spec) => _raster.TryFillPolygon(frame, in spec);

    public virtual bool TryDrawText(IFrame frame, in TextSpec spec) => _raster.TryDrawText(frame, in spec);

    public virtual bool TryMeasureText(IFrame frame, in TextSpec spec, out TextMetrics metrics)
        => _raster.TryMeasureText(frame, in spec, out metrics);

    /// <summary>切片版：直接转发，不再 <c>new string(...)</c>。</summary>
    public virtual bool TryMeasureText(IFrame frame, ReadOnlySpan<char> text, in TextStyle style, out TextMetrics metrics)
        => _raster.TryMeasureText(frame, text, in style, out metrics);

    public virtual bool TryAcquirePixels(IFrame frame, out PixelLease lease)
        => _raster.TryAcquirePixels(frame, out lease);

    public virtual void Dispose() => _raster.Dispose();
}
