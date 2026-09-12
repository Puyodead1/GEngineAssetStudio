using AssetStudio;

namespace AssetStudio.GEngine;

public sealed class GEnginePlugin : IAssetStudioPlugin
{
    public string Id => "gengine";
    public string DisplayName => "G Engine Asset Studio";

    public IAssetProject CreateProject()
    {
        return new AssetService();
    }
}