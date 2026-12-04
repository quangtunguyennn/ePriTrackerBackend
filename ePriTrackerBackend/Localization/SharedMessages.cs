namespace ePriTrackerBackend
{
    /// <summary>
    /// Marker type for IStringLocalizer: translations live in Resources/SharedMessages.{culture}.resx.
    /// KEY = the English sentence itself (English is the default, no file needed); missing translation → the English sentence is kept.
    /// The class lives in the root namespace and NOT next to the .resx file so the resource name is "ePriTrackerBackend.Resources.SharedMessages".
    /// </summary>
    public sealed class SharedMessages
    {
    }
}
