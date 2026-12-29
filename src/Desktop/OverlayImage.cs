using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace BandHeartRate.Desktop;

// The WIC decoder reads only the active GIF frame. We composite partial updates
// onto a single reusable bitmap instead of retaining an expanded frame list.
internal sealed class OverlayImage : IDisposable
{
    private const long MaxMemoryGifBytes = 8 * 1024 * 1024;
    private Stream? _stream;
    private GifBitmapDecoder? _gif;
    private WriteableBitmap? _bitmap;
    private int[] _pixels = [], _scratch = [];
    private int[]? _restore;
    private Int32Rect _previous;
    private int _disposal, _index;
    private long _next;
    public BitmapSource? Source { get; private set; }
    public string? FileName { get; private set; }
    public string? Error { get; private set; }
    public bool Animated => _gif != null;
    public long NextFrame => Animated ? _next : long.MaxValue;

    public void Load(string? path, int maxDimension, bool reload = false)
    {
        if (!reload && string.Equals(path, FileName, StringComparison.OrdinalIgnoreCase)) return;
        Dispose();
        if (string.IsNullOrWhiteSpace(path)) return;
        FileName = path;
        try
        {
            string fullPath = Path.GetFullPath(path, AppContext.BaseDirectory);
            if (fullPath.StartsWith(@"\\", StringComparison.Ordinal)) throw new InvalidDataException();
            var fileStream = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            _stream = fileStream;
            var decoder = BitmapDecoder.Create(_stream, BitmapCreateOptions.PreservePixelFormat,
                BitmapCacheOption.None);
            if (decoder is GifBitmapDecoder gif && gif.Frames.Count > 1)
            {
                var metadata = gif.Metadata as BitmapMetadata;
                int w = Read(metadata, "/logscrdesc/Width", gif.Frames[0].PixelWidth);
                int h = Read(metadata, "/logscrdesc/Height", gif.Frames[0].PixelHeight);
                if (w < 1 || h < 1 || (long)w * h > 2_097_152)
                    throw new InvalidDataException("GIF 画布超过 2097152 像素，请缩小后使用。");
                if (fileStream.Length <= MaxMemoryGifBytes)
                {
                    var memory = new MemoryStream((int)fileStream.Length);
                    fileStream.Position = 0;
                    fileStream.CopyTo(memory);
                    fileStream.Dispose();
                    memory.Position = 0;
                    _stream = memory;
                    gif = new GifBitmapDecoder(_stream, BitmapCreateOptions.PreservePixelFormat,
                        BitmapCacheOption.None);
                }
                _gif = gif;
                _bitmap = new WriteableBitmap(w, h, 96, 96, PixelFormats.Pbgra32, null);
                _pixels = new int[w * h];
                _scratch = new int[w * h];
                Source = _bitmap;
                Advance(Environment.TickCount64);
                return;
            }

            var first = decoder.Frames[0];
            var image = new BitmapImage();
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.StreamSource = _stream;
            if (Math.Max(first.PixelWidth, first.PixelHeight) > maxDimension)
            {
                if (first.PixelWidth >= first.PixelHeight) image.DecodePixelWidth = maxDimension;
                else image.DecodePixelHeight = maxDimension;
            }
            _stream.Position = 0;
            image.EndInit();
            image.Freeze();
            Source = image;
            _stream.Dispose();
            _stream = null;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Fail(path, ex);
        }
    }

    private static int Read(BitmapMetadata? metadata, string key, int fallback = 0)
    {
        try { return metadata?.GetQuery(key) is object number ? Convert.ToInt32(number) : fallback; }
        catch (NotSupportedException) { return fallback; }
    }

    public void Advance(long now)
    {
        if (_gif == null || _bitmap == null || now < _next) return;
        try
        {
            int width = _bitmap.PixelWidth;
            if (_index == 0) Array.Clear(_pixels);
            else if (_disposal == 2)
            {
                for (int row = 0; row < _previous.Height; ++row)
                    Array.Clear(_pixels, (_previous.Y + row) * width + _previous.X, _previous.Width);
            }
            else if (_disposal == 3 && _restore != null) _restore.CopyTo(_pixels, 0);

            var frame = _gif.Frames[_index];
            var meta = frame.Metadata as BitmapMetadata;
            int x = Read(meta, "/imgdesc/Left"), y = Read(meta, "/imgdesc/Top");
            int w = frame.PixelWidth, h = frame.PixelHeight;
            if (x < 0 || y < 0 || w > width - x || h > _bitmap.PixelHeight - y)
                throw new InvalidDataException();
            _disposal = Read(meta, "/grctlext/Disposal");
            if (_disposal == 3) _pixels.CopyTo(_restore ??= new int[_pixels.Length], 0);
            var converted = new FormatConvertedBitmap(frame, PixelFormats.Pbgra32, null, 0);
            converted.CopyPixels(_scratch, w * sizeof(int), 0);
            for (int row = 0; row < h; row++)
            {
                int dest = (row + y) * width + x;
                for (int col = 0; col < w; col++)
                {
                    int pixel = _scratch[row * w + col];
                    if ((pixel & 0xff000000) != 0) _pixels[dest + col] = pixel;
                }
            }
            _bitmap.WritePixels(new Int32Rect(0, 0, width, _bitmap.PixelHeight), _pixels, width * 4, 0);
            _previous = new Int32Rect(x, y, w, h);
            int delay = Read(meta, "/grctlext/Delay", 10);
            _next = now + (delay <= 1 ? 100 : Math.Max(33, delay * 10));
            _index = (_index + 1) % _gif.Frames.Count;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { Fail(FileName!, ex); }
    }

    private void Fail(string path, Exception ex)
    {
        Dispose();
        FileName = path;
        Error = ex is InvalidDataException && ex.Message.StartsWith("GIF", StringComparison.Ordinal)
            ? ex.Message : "图片不可用，请重新选择本地 PNG、JPG 或 GIF。";
    }

    public void Dispose()
    {
        Source = null;
        _gif = null;
        _bitmap = null;
        _stream?.Dispose();
        _stream = null;
        _pixels = _scratch = [];
        _restore = null;
        _index = _disposal = 0;
        _next = 0;
        FileName = Error = null;
    }
}
