namespace PocketMC.App.Navigation;

/// <summary>Pauses display work without affecting the server or losing back-stack state.</summary>
public interface IActiveDesktopRoute
{
    void SetRouteActive(bool active);
}
