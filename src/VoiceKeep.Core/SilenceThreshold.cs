namespace VoiceKeep.Core;

public static class SilenceThreshold
{
    public const int DefaultSeconds = 5;
    public static IReadOnlyList<int> Options { get; } = Array.AsReadOnly(new[] { DefaultSeconds, 10, 30 });

    public static void Validate(int seconds)
    {
        if (!Options.Contains(seconds))
            throw new ArgumentOutOfRangeException(nameof(seconds), "無発話の短縮基準は5秒・10秒・30秒から指定してください。");
    }
}
