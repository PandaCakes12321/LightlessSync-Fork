using LightlessSync.API.Data.Enum;
using LightlessSync.PlayerData.Handlers;
using LightlessSync.Services;
using LightlessSync.Services.ActorTracking;
using LightlessSync.Services.Mediator;
using Microsoft.Extensions.Logging;

namespace LightlessSync.PlayerData.Factories;

public sealed class GameObjectHandlerFactory(
    ILoggerFactory loggerFactory,
    PerformanceCollectorService performanceCollector,
    LightlessMediator mediator,
    DalamudUtilService dalamudUtil,
    ActorObjectService actorObjects)
{
    public GameObjectHandler CreateDeferred(ObjectKind objectKind, Func<nint> getAddressFunc, bool isPlayerRelated = false)
    {
        return Create(objectKind, getAddressFunc, isPlayerRelated, initializeImmediately: false);
    }

    public Task<GameObjectHandler> CreateAsync(
        ObjectKind objectKind,
        Func<nint> getAddressFunc,
        bool isPlayerRelated = false,
        CancellationToken cancellationToken = default)
    {
        return dalamudUtil.RunOnFrameworkThread(
            () => CreateOnFramework(objectKind, getAddressFunc, isPlayerRelated),
            cancellationToken);
    }

    public GameObjectHandler CreateOnFramework(ObjectKind objectKind, Func<nint> getAddressFunc, bool isPlayerRelated = false)
    {
        dalamudUtil.EnsureIsOnFramework();

        return Create(objectKind, getAddressFunc, isPlayerRelated, initializeImmediately: true);
    }

    private GameObjectHandler Create(
        ObjectKind objectKind,
        Func<nint> getAddressFunc,
        bool isPlayerRelated,
        bool initializeImmediately)
    {
        return new GameObjectHandler(
            loggerFactory.CreateLogger<GameObjectHandler>(),
            performanceCollector,
            mediator,
            dalamudUtil,
            actorObjects,
            objectKind,
            getAddressFunc,
            isPlayerRelated,
            initializeImmediately);
    }
}
