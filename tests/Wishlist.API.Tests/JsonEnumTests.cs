using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Wishlist.Application.DTOs;
using Wishlist.Domain.Enums;

namespace Wishlist.API.Tests;

/// <summary>
/// The web app compares a reservation's status with "Reserved" and "Bought";
/// sent as 0 or 1, the "Mark as bought" button never showed (#181).
/// </summary>
public class JsonEnumTests : IClassFixture<InMemoryApi>
{
    private readonly InMemoryApi _api;

    public JsonEnumTests(InMemoryApi api) => _api = api;

    [Theory]
    [InlineData(GiftClaimStatus.Reserved, "Reserved")]
    [InlineData(GiftClaimStatus.Bought, "Bought")]
    public void Claim_status_is_sent_as_its_name(GiftClaimStatus status, string expected)
    {
        var options = _api.Services.GetRequiredService<IOptions<JsonOptions>>().Value.JsonSerializerOptions;
        var claim = new GiftClaimDto(Guid.NewGuid(), Guid.NewGuid(), status, IsClaimedByMe: true, ExpiresAt: null);

        using var json = JsonDocument.Parse(JsonSerializer.Serialize(claim, options));

        Assert.Equal(expected, json.RootElement.GetProperty("status").GetString());
    }
}
