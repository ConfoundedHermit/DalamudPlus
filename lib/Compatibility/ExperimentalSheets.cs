using Lumina.Text.ReadOnly;

namespace Lumina.Excel.Sheets.Experimental;

// Preserve the getters used by existing plugins while the generator owns the column offsets.
public readonly partial struct FishParameter
{
    [Obsolete("Use IntuitionAppear.")]
    public ReadOnlySeString Unknown_70_1 => this.IntuitionAppear;

    [Obsolete("Use IntuitionFade.")]
    public ReadOnlySeString Unknown_70_2 => this.IntuitionFade;

    [Obsolete("Use IntuitionCatch.")]
    public ReadOnlySeString Unknown_70_3 => this.IntuitionCatch;
}

public readonly partial struct MainCommand
{
    [Obsolete("Use McAggreIndex.")]
    public byte Unknown0 => this.McAggreIndex;
}
