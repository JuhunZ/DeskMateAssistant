using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace DeskMateAssistant.Services;

public sealed class ScreenChangeDetector
{
    private const int SampleWidth = 32;
    private const int SampleHeight = 18;
    private byte[]? _previous;

    public bool HasMaterialChange(byte[] png)
    {
        using var stream = new MemoryStream(png, writable: false);
        var decoder = new PngBitmapDecoder(stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
        var source = decoder.Frames[0];
        var scaled = new TransformedBitmap(source, new ScaleTransform(SampleWidth / source.Width, SampleHeight / source.Height));
        var grayscale = new FormatConvertedBitmap(scaled, PixelFormats.Gray8, null, 0);
        var current = new byte[SampleWidth * SampleHeight];
        grayscale.CopyPixels(current, SampleWidth, 0);
        if (_previous is null)
        {
            _previous = current;
            return false;
        }

        var changed = 0;
        for (var index = 0; index < current.Length; index++)
            if (Math.Abs(current[index] - _previous[index]) >= 24) changed++;
        _previous = current;
        return changed / (double)current.Length >= 0.08;
    }

    public void Reset() => _previous = null;
}
