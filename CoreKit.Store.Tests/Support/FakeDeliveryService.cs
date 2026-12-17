using CoreKit.Delivery.Contracts;

namespace CoreKit.Store.Tests.Support;

/// <summary>In-memory delivery settings for Store composition tests
/// (public profile, completeness, eligibility). The real settings rules
/// are proven in CoreKit.Delivery.Tests.</summary>
internal sealed class FakeDeliveryService : IDeliveryService
{
    private readonly Dictionary<Guid, BranchDeliverySettingsDto> _settings = new();

    public void Set(Guid branchId, bool enabled, decimal fee = 0m, decimal? radius = null,
        string areaType = DeliveryAreaTypes.Radius, IReadOnlyList<GeoPointDto>? polygon = null,
        IReadOnlyList<DeliveryZoneDto>? zones = null)
        => _settings[branchId] = new BranchDeliverySettingsDto(
            branchId, enabled, fee, radius, areaType, polygon, null, null,
            Zones: zones);

    public Task<DeliveryResult<BranchDeliverySettingsDto>> UpdateSettingsAsync(
        Guid branchId, UpdateDeliverySettingsRequest request, CancellationToken ct = default)
    {
        var existing = _settings.TryGetValue(branchId, out var found) ? found : null;
        var dto = new BranchDeliverySettingsDto(branchId, request.Enabled,
            request.DeliveryFeeAmount, request.DeliveryRadiusKm,
            string.IsNullOrWhiteSpace(request.DeliveryAreaType)
                ? DeliveryAreaTypes.Radius : request.DeliveryAreaType.Trim().ToLowerInvariant(),
            request.DeliveryPolygon ?? existing?.DeliveryPolygon, null, null);
        _settings[branchId] = dto;
        return Task.FromResult(DeliveryResult<BranchDeliverySettingsDto>.Success(dto));
    }

    public Task<BranchDeliverySettingsDto?> GetSettingsForBranchSystemAsync(
        Guid tenantId, Guid branchId, CancellationToken ct = default)
        => Task.FromResult<BranchDeliverySettingsDto?>(
            _settings.TryGetValue(branchId, out var dto)
                ? dto
                : new BranchDeliverySettingsDto(branchId, false, 0m, null,
                    DeliveryAreaTypes.Radius, null, null, null));

    public Task<IReadOnlyDictionary<Guid, BranchDeliverySettingsDto>> GetSettingsForBranchesSystemAsync(
        Guid tenantId, IReadOnlyList<Guid> branchIds, CancellationToken ct = default)
        => Task.FromResult<IReadOnlyDictionary<Guid, BranchDeliverySettingsDto>>(
            branchIds.ToDictionary(id => id, id => _settings.TryGetValue(id, out var dto)
                ? dto
                : new BranchDeliverySettingsDto(id, false, 0m, null,
                    DeliveryAreaTypes.Radius, null, null, null)));

    public Task<DeliveryResult<BranchDeliverySettingsDto>> GetSettingsAsync(Guid branchId, CancellationToken ct = default)
        => throw new NotImplementedException();
    public Task<DeliveryQuoteDto> QuoteAsync(Guid tenantId, Guid branchId, decimal? latitude, decimal? longitude, CancellationToken ct = default)
        => throw new NotImplementedException();
    public Task<DeliveryResult<DeliveryQuoteDto>> CheckAsync(Guid branchId, DeliveryCheckRequest request, CancellationToken ct = default)
        => throw new NotImplementedException();
    public Task EnsureJobAsync(Guid tenantId, Guid orderId, Guid branchId, CancellationToken ct = default)
        => Task.CompletedTask;
    public Task<DeliveryResult<DeliveryJobDto>> AssignRiderAsync(Guid orderId, AssignDeliveryRiderRequest request, CancellationToken ct = default)
        => throw new NotImplementedException();
    public Task<DeliveryResult<DeliveryJobDto>> TransitionAsync(Guid orderId, DeliveryTransitionRequest request, CancellationToken ct = default)
        => throw new NotImplementedException();
    public Task<DeliveryResult<DeliveryOrderDetailDto>> GetJobAsync(Guid orderId, CancellationToken ct = default)
        => throw new NotImplementedException();
    public Task<IReadOnlyDictionary<Guid, DeliveryJobDto>> GetJobsAsync(Guid tenantId, IReadOnlyList<Guid> orderIds, CancellationToken ct = default)
        => Task.FromResult<IReadOnlyDictionary<Guid, DeliveryJobDto>>(new Dictionary<Guid, DeliveryJobDto>());
    public Task<IReadOnlyList<DeliveryHistoryDto>> GetHistoryAsync(Guid tenantId, Guid orderId, CancellationToken ct = default)
        => Task.FromResult<IReadOnlyList<DeliveryHistoryDto>>(Array.Empty<DeliveryHistoryDto>());
    public Task<DeliveryResult<DeliveryBoardDto>> GetBoardAsync(Guid? branchId, DeliveryStatus? status, CancellationToken ct = default)
        => throw new NotImplementedException();
    public Task OnOrderCancelledAsync(Guid tenantId, Guid orderId, CancellationToken ct = default)
        => Task.CompletedTask;
    public Task<bool> IsDeliveredAsync(Guid tenantId, Guid orderId, CancellationToken ct = default)
        => Task.FromResult(false);
}
