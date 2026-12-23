using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NexusMods.Networking.NexusWebApi.Errors;

namespace NexusMods.Networking.NexusWebApi.Tests;

public class GraphQlResultTests
{
    [Fact]
    public void ErrorIsFoundByItsType()
    {
        var result = new GraphQlResult<string, NotFound>(new NotFound { Message = "gone" });

        result.TryGetError(out var error).Should().BeTrue();
        error!.Message.Should().Be("gone");
    }

    [Fact]
    public void LookupWithoutItemsIsNotFound()
    {
        var result = new GraphQlResult<string[], NotFound>(Array.Empty<string>()).ExpectOne(NullLogger.Instance, "Mod 1");

        result.HasData.Should().BeFalse();
        result.TryGetError(out var error).Should().BeTrue();
        error!.Message.Should().Contain("Mod 1");
    }
}
