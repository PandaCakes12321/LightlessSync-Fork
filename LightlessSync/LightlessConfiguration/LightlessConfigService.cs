using LightlessSync.LightlessConfiguration.Configurations;

namespace LightlessSync.LightlessConfiguration;

public class LightlessConfigService : ConfigurationServiceBase<LightlessConfig>
{
    public const string ConfigName = "config.json";
    internal CacheDirectoryAvailability CacheDirectory { get; } = new();

    public LightlessConfigService(string configDir) : base(configDir)
    {
    }

    public override string ConfigurationName => ConfigName;

    internal bool IsSetupReadyForDisplay(LightlessConfig current)
        => current.HasCompletedSetup() && CacheDirectory.IsAvailable(current.CacheFolder);
}