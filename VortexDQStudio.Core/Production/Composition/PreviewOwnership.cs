namespace VortexDQStudio.Production.Composition;

/// <summary>
/// Which composer feeds the preview during a make-before-break hand-over. The preview follows
/// the newest composer once it delivers a frame and never goes back to an older one. The check
/// happens before the consumer reserves its one preview slot, so a refused frame never holds a
/// reservation; a frame that was offered is always delivered.
/// </summary>
internal sealed class PreviewOwnership
{
    private readonly object _sync = new();
    private int _owner;

    /// <summary>Whether a frame from composer <paramref name="sequence"/> may be offered to the consumer.</summary>
    public bool MayOffer(int sequence)
    {
        lock (_sync)
        {
            return sequence >= _owner;
        }
    }

    /// <summary>Records that composer <paramref name="sequence"/> delivered a frame.</summary>
    public void Delivered(int sequence)
    {
        lock (_sync)
        {
            if (sequence > _owner)
            {
                _owner = sequence;
            }
        }
    }
}
