using System.Configuration;

namespace SimpleVideoCompressor;

internal sealed class UserSettings : ApplicationSettingsBase
{
    private static readonly UserSettings defaultInstance =
        (UserSettings)Synchronized(new UserSettings());

    public static UserSettings Default => defaultInstance;

    [UserScopedSetting]
    [DefaultSettingValue("")]
    public string OutputFolder
    {
        get => (string)this[nameof(OutputFolder)];
        set => this[nameof(OutputFolder)] = value;
    }

    [UserScopedSetting]
    [DefaultSettingValue("")]
    public string LastInputFolder
    {
        get => (string)this[nameof(LastInputFolder)];
        set => this[nameof(LastInputFolder)] = value;
    }

    [UserScopedSetting]
    [DefaultSettingValue("0")]
    public int SelectedPreset
    {
        get => (int)this[nameof(SelectedPreset)];
        set => this[nameof(SelectedPreset)] = value;
    }
}