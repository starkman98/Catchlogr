namespace Catchlogr.Sync.Abstractions;

/// <summary>Outcome of the catch download and its private species dependencies.</summary>
public enum CatchRefreshResult
{
    /// <summary>A deferred batch leaves any previous recovery work pending.</summary>
    Deferred,

    /// <summary>The private list or a required private identity was unavailable.</summary>
    MissingSpecies,

    /// <summary>The membership snapshot was incomplete.</summary>
    MissingTallies,

    /// <summary>The list and catch batch both finished, including an empty batch.</summary>
    Complete
}
