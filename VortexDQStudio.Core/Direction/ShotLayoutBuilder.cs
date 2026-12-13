using System.Security.Cryptography;
using System.Text;
using VortexDQStudio.Models;
using VortexDQStudio.Production;

namespace VortexDQStudio.Direction;

/// <summary>
/// Turns a director shot into program layers. The host's own design is kept: decorative layers
/// (text, symbols, images, timers, clips) of the active scene stay on top, and the "Host" shot is
/// exactly the active scene. Camera and screen tiles are generated for the people in the shot.
/// </summary>
public static class ShotLayoutBuilder
{
    private static readonly HashSet<string> VideoLayerTypes = new(StringComparer.Ordinal) { "webcam", "guest", "screen", "game" };

    public static ProgramComposition Build(
        Shot shot,
        StudioSceneConfiguration activeScene,
        IReadOnlyList<StudioSceneConfiguration> scenes,
        IReadOnlyCollection<string> onAirGuests,
        IReadOnlyCollection<string> liveScreens,
        bool hostWebcamAvailable)
    {
        ArgumentNullException.ThrowIfNull(shot);
        ArgumentNullException.ThrowIfNull(activeScene);
        if (shot.Kind == ShotKind.Scene)
        {
            var scene = scenes.FirstOrDefault(candidate => string.Equals(candidate.Name, shot.SceneName, StringComparison.OrdinalIgnoreCase))
                ?? activeScene;
            return FromScene(scene, onAirGuests, hostWebcamAvailable);
        }

        if (shot.Kind == ShotKind.Host)
        {
            var hostScene = FromScene(activeScene, [], hostWebcamAvailable);
            return hostScene with { SceneName = activeScene.Name };
        }

        var decor = activeScene.Layers.Where(layer => !VideoLayerTypes.Contains(layer.Type)).ToArray();
        var tiles = new List<StudioSceneLayerConfiguration>();
        var people = shot.Participants.Where(id => id == "host" ? hostWebcamAvailable : onAirGuests.Contains(id)).ToList();
        switch (shot.Kind)
        {
            case ShotKind.Speaker when shot.Focus is { } focus:
            {
                tiles.Add(Tile(shot, focus, 30, 150, 660, 700));
                var others = people.Where(id => id != focus).Take(3).ToArray();
                var height = others.Length == 0 ? 0 : Math.Min(260, (940 - 20 * (others.Length - 1)) / others.Length);
                for (var index = 0; index < others.Length; index++)
                {
                    tiles.Add(Tile(shot, others[index], 720, 30 + index * (height + 20), 260, height));
                }

                break;
            }

            case ShotKind.Conversation:
            {
                var pair = people.Take(2).ToArray();
                for (var index = 0; index < pair.Length; index++)
                {
                    tiles.Add(Tile(shot, pair[index], 20 + index * 490, 220, 470, 560));
                }

                break;
            }

            case ShotKind.ScreenShare when shot.Focus is { } presenter && liveScreens.Contains(presenter):
            {
                tiles.Add(new StudioSceneLayerConfiguration
                {
                    Id = StableId(shot, "screen"),
                    Type = "guest",
                    Name = Truncate($"{presenter} screen"),
                    SourceName = ProductionEngine.ScreenFeedName(presenter),
                    X = 20,
                    Y = 20,
                    Width = 760,
                    Height = 960,
                });
                var cameras = new[] { presenter, "host" }.Where(id => id == "host" ? hostWebcamAvailable : onAirGuests.Contains(id)).ToArray();
                for (var index = 0; index < cameras.Length; index++)
                {
                    tiles.Add(Tile(shot, cameras[index], 800, 20 + index * 240, 180, 220));
                }

                break;
            }

            default:
            {
                var members = people.Count == 0 ? (hostWebcamAvailable ? ["host"] : []) : people;
                var columns = (int)Math.Ceiling(Math.Sqrt(members.Count));
                var rows = columns == 0 ? 0 : (int)Math.Ceiling(members.Count / (double)columns);
                const int margin = 12;
                var width = columns == 0 ? 0 : (1000 - margin * (columns + 1)) / columns;
                var height = rows == 0 ? 0 : (1000 - margin * (rows + 1)) / rows;
                for (var index = 0; index < members.Count; index++)
                {
                    var column = index % columns;
                    var row = index / columns;
                    tiles.Add(Tile(shot, members[index], margin + column * (width + margin), margin + row * (height + margin), width, height));
                }

                break;
            }
        }

        var guestFeeds = tiles.Where(layer => layer.Type == "guest").Select(layer => layer.SourceName).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        return new ProgramComposition(
            shot.Describe(id => id == "host" ? "Host" : id),
            [.. tiles, .. decor],
            tiles.Any(layer => layer.Type == "webcam"),
            guestFeeds);
    }

    /// <summary>A host-designed scene as the program (manual control, or a director "scene" shot).</summary>
    public static ProgramComposition FromScene(
        StudioSceneConfiguration scene,
        IReadOnlyCollection<string> onAirGuests,
        bool hostWebcamAvailable)
    {
        var guestLayers = scene.Layers.Where(layer => layer.Type == "guest").Select(layer => layer.SourceName).ToArray();
        var feeds = guestLayers.Length > 0
            ? guestLayers.Where(onAirGuests.Contains).ToArray()
            : scene.PartyMode ? onAirGuests.ToArray() : [];
        var showWebcam = hostWebcamAvailable && scene.WebcamEnabled;
        return new ProgramComposition(scene.Name, scene.Layers.ToArray(), showWebcam, feeds);
    }

    private static StudioSceneLayerConfiguration Tile(Shot shot, string participant, int x, int y, int width, int height)
    {
        var isHost = participant == "host";
        return new StudioSceneLayerConfiguration
        {
            Id = StableId(shot, participant),
            Type = isHost ? "webcam" : "guest",
            Name = Truncate(isHost ? "Host camera" : $"{participant} camera"),
            SourceName = isHost ? "" : participant,
            X = Math.Clamp(x, 0, 999),
            Y = Math.Clamp(y, 0, 999),
            Width = Math.Clamp(width, 1, 1000 - Math.Clamp(x, 0, 999)),
            Height = Math.Clamp(height, 1, 1000 - Math.Clamp(y, 0, 999)),
        };
    }

    private static string StableId(Shot shot, string slot)
    {
        // Stable ids keep the composer fingerprint unchanged when the same shot is requested again.
        var key = $"{shot.Kind}|{shot.Focus}|{string.Join(',', shot.Participants)}|{slot}";
        return new Guid(MD5.HashData(Encoding.UTF8.GetBytes(key))).ToString("N");
    }

    private static string Truncate(string value) => value.Length <= 64 ? value : value[..64];
}
