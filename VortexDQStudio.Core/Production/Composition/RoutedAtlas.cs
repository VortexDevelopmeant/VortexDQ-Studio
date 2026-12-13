using System.Globalization;
using System.Text;

namespace VortexDQStudio.Production.Composition;

/// <summary>Where one routed source sits inside the <see cref="RoutedAtlas"/> frame.</summary>
public sealed record RoutedAtlasTile(RoutedVideoInput Input, int Y);

/// <summary>
/// Every routed source (webcam and guests) reaches the composer as one raw yuv420p frame, with
/// the sources stacked top to bottom, and the composer crops them apart again (a crop is free).
/// <para>
/// FFmpeg's scheduler only lets the filter graph read from the one input it is waiting for, so
/// each live input adds its own wait to every composed frame. With a pipe per guest those
/// waits added up: three guests at 1080p60 brought the program down to about 15 fps with
/// FFmpeg mostly idle. A single atlas keeps the composer at two live video inputs (desktop and
/// atlas) however many guests are connected.
/// </para>
/// </summary>
public sealed record RoutedAtlas(int Width, int Height, IReadOnlyList<RoutedAtlasTile> Tiles)
{
    public int FrameBytes => Width * Height * 3 / 2;

    /// <summary>The atlas for a plan, or null when nothing is routed.</summary>
    public static RoutedAtlas? For(ComposerPlan plan)
    {
        var inputs = new List<RoutedVideoInput>();
        if (plan.Webcam is { } webcam)
        {
            inputs.Add(webcam);
        }

        inputs.AddRange(plan.Guests.Select(guest => guest.Input));
        if (inputs.Count == 0)
        {
            return null;
        }

        var tiles = new List<RoutedAtlasTile>(inputs.Count);
        var y = 0;
        foreach (var input in inputs)
        {
            if (input.Width <= 0 || input.Height <= 0 || input.Width % 2 != 0 || input.Height % 2 != 0)
            {
                throw new ArgumentException($"Routed source '{input.SourceId}' must have even, positive dimensions.", nameof(plan));
            }

            tiles.Add(new RoutedAtlasTile(input, y));
            y += input.Height;
        }

        return new RoutedAtlas(inputs.Max(input => input.Width), y, tiles);
    }

    public RoutedAtlasTile Tile(string sourceId) =>
        Tiles.FirstOrDefault(tile => tile.Input.SourceId == sourceId)
        ?? throw new KeyNotFoundException($"Routed source '{sourceId}' is not part of this composition.");

    /// <summary>Copies a tightly packed yuv420p frame of <paramref name="tile"/> into the atlas.</summary>
    public void Blit(RoutedAtlasTile tile, ReadOnlySpan<byte> source, Span<byte> atlas)
    {
        var (width, height) = (tile.Input.Width, tile.Input.Height);
        for (var row = 0; row < height; row++)
        {
            source.Slice(row * width, width).CopyTo(atlas.Slice((tile.Y + row) * Width, width));
        }

        var chromaWidth = width / 2;
        var sourceChroma = width * height;
        var sourcePlane = chromaWidth * (height / 2);
        var atlasChroma = Width * Height;
        var atlasPlane = Width / 2 * (Height / 2);
        for (var plane = 0; plane < 2; plane++)
        {
            for (var row = 0; row < height / 2; row++)
            {
                source.Slice(sourceChroma + plane * sourcePlane + row * chromaWidth, chromaWidth)
                    .CopyTo(atlas.Slice(atlasChroma + plane * atlasPlane + (tile.Y / 2 + row) * (Width / 2), chromaWidth));
            }
        }
    }

    /// <summary>Paints one tile black (limited range).</summary>
    public void Clear(RoutedAtlasTile tile, Span<byte> atlas)
    {
        var (width, height) = (tile.Input.Width, tile.Input.Height);
        for (var row = 0; row < height; row++)
        {
            atlas.Slice((tile.Y + row) * Width, width).Fill(16);
        }

        var atlasChroma = Width * Height;
        var atlasPlane = Width / 2 * (Height / 2);
        for (var plane = 0; plane < 2; plane++)
        {
            for (var row = 0; row < height / 2; row++)
            {
                atlas.Slice(atlasChroma + plane * atlasPlane + (tile.Y / 2 + row) * (Width / 2), width / 2).Fill(128);
            }
        }
    }
}

/// <summary>
/// Hands out filter labels for routed sources while a graph is built (each use gets its own
/// crop of the atlas, so a source may appear more than once), then writes the split and crops.
/// </summary>
internal sealed class RoutedAtlasLabels
{
    private readonly RoutedAtlas? _atlas;
    private readonly List<(string Label, RoutedAtlasTile Tile)> _uses = [];

    public RoutedAtlasLabels(RoutedAtlas? atlas) => _atlas = atlas;

    public string Take(string sourceId)
    {
        var tile = (_atlas ?? throw new InvalidOperationException("Nothing is routed into this composition.")).Tile(sourceId);
        var label = $"routed{_uses.Count}";
        _uses.Add((label, tile));
        return label;
    }

    public void Append(StringBuilder filter, int? atlasInput)
    {
        if (_atlas is null || atlasInput is not { } input)
        {
            return;
        }

        filter.Append(";[").Append(input.ToString(CultureInfo.InvariantCulture)).Append(":v:0]");
        if (_uses.Count == 0)
        {
            filter.Append("nullsink");
            return;
        }

        if (_uses.Count > 1)
        {
            filter.Append("split=").Append(_uses.Count);
            for (var index = 0; index < _uses.Count; index++)
            {
                filter.Append("[atlas").Append(index).Append(']');
            }
        }

        for (var index = 0; index < _uses.Count; index++)
        {
            var (label, tile) = _uses[index];
            if (_uses.Count > 1)
            {
                filter.Append(";[atlas").Append(index).Append(']');
            }

            filter.Append(CultureInfo.InvariantCulture, $"crop={tile.Input.Width}:{tile.Input.Height}:0:{tile.Y}[{label}]");
        }
    }
}
