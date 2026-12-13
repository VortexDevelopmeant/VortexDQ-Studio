using System.Text;

namespace VortexDQStudio.Services;

public sealed record BroadcastChatLine(string SenderName, string Text, DateTimeOffset SentAt);

public sealed class BroadcastChatOverlayService
{
    private const int MaximumMessages = 6;
    private const int MaximumLineLength = 140;
    private readonly object _sync = new();
    private IReadOnlyList<BroadcastChatLine> _relayMessages = [];
    private IReadOnlyList<BroadcastChatLine> _youtubeMessages = [];
    private readonly string _textFilePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "VortexDQ",
        "broadcast-chat-overlay.txt");

    public string TextFilePath => _textFilePath;

    public IReadOnlyList<BroadcastChatLine> Messages
    {
        get
        {
            lock (_sync)
            {
                return _relayMessages.Concat(_youtubeMessages)
                    .OrderBy(message => message.SentAt)
                    .ToArray();
            }
        }
    }

    public void SetRelayMessages(IEnumerable<BroadcastChatLine> messages)
    {
        ArgumentNullException.ThrowIfNull(messages);
        SetMessages(messages, isYouTube: false);
    }

    public void SetYouTubeMessages(IEnumerable<BroadcastChatLine> messages)
    {
        ArgumentNullException.ThrowIfNull(messages);
        SetMessages(messages, isYouTube: true);
    }

    internal static string FormatMessages(IEnumerable<BroadcastChatLine> messages) =>
        string.Join(
            Environment.NewLine,
            messages
                .OrderBy(message => message.SentAt)
                .TakeLast(MaximumMessages)
                .Select(message => $"{Clean(message.SenderName)}: {Clean(message.Text)}")
                .Where(line => line.Length > 2)
                .Select(line => line.Length <= MaximumLineLength
                    ? line
                    : line[..(MaximumLineLength - 3)] + "..."));

    private void SetMessages(IEnumerable<BroadcastChatLine> messages, bool isYouTube)
    {
        lock (_sync)
        {
            if (isYouTube)
            {
                _youtubeMessages = messages.ToArray();
            }
            else
            {
                _relayMessages = messages.ToArray();
            }

            var directory = Path.GetDirectoryName(_textFilePath)
                ?? throw new InvalidOperationException("The chat overlay path has no parent directory.");
            Directory.CreateDirectory(directory);
            var temporaryPath = $"{_textFilePath}.{Guid.NewGuid():N}.tmp";
            try
            {
                File.WriteAllText(
                    temporaryPath,
                    FormatMessages(_relayMessages.Concat(_youtubeMessages)),
                    new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
                File.Move(temporaryPath, _textFilePath, overwrite: true);
            }
            finally
            {
                if (File.Exists(temporaryPath))
                {
                    File.Delete(temporaryPath);
                }
            }
        }
    }

    private static string Clean(string value) =>
        new string(value
            .Select(character => char.IsControl(character) ? ' ' : character)
            .ToArray())
            .Trim();
}
