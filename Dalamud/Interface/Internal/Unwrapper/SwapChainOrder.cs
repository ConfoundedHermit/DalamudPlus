namespace Dalamud.Interface.Internal.Unwrapper;

/// <summary>Identifies the path reached from the game's live interface. Inspection stops at NvPresent.</summary>
internal enum SwapChainOrder
{
    /// <summary>Ownership or traversal could not be established.</summary>
    Unknown,

    /// <summary>The game uses the system runtime directly.</summary>
    System,

    /// <summary>The game uses NvPresent directly. The layers beneath it are unknown.</summary>
    NvPresent,

    /// <summary>The selected ReShade proxy forwards to the system runtime.</summary>
    ReShadeAboveSystem,

    /// <summary>The selected ReShade proxy forwards to NvPresent.</summary>
    ReShadeAboveNvPresent,
}
