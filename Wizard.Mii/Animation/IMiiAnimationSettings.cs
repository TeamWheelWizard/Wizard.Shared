namespace WheelWizard.MiiAnimations;

/// <summary>Whether Miis may move, supplied by the host app.</summary>
public interface IMiiAnimationSettings
{
    bool Enabled { get; }

    /// <summary>Fired when <see cref="Enabled"/> changes.</summary>
    event Action? Changed;
}
