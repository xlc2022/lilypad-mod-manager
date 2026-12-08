using System.Text.Json;
using FluentAssertions;
using NexusMods.Abstractions.Collections.Json;

namespace NexusMods.Collections.Tests;

public class CollectionLoadOrderJsonTests
{
    [Fact]
    public void NamedLoadOrdersAreRead()
    {
        // Shape written by Vortex's collections extension (file_based_loadorder/collections/loadOrder.ts).
        const string json = """
        {
          "info": { "author": "someone", "authorUrl": "", "name": "Test", "description": "", "domainName": "cyberpunk2077" },
          "mods": [],
          "modRules": [],
          "loadOrder": [],
          "fbLoadOrders": [
            {
              "id": "cyberpunk2077-archive",
              "entries": [
                { "id": "b.archive", "name": "b.archive", "enabled": true, "modId": "vortex-mod-1" },
                { "id": "a.archive", "name": "a.archive", "enabled": true, "modId": "vortex-mod-2" }
              ]
            }
          ]
        }
        """;

        var root = JsonSerializer.Deserialize<CollectionRoot>(json)!;

        root.NamedLoadOrders.Should().ContainSingle();
        root.NamedLoadOrders[0].Id.Should().Be("cyberpunk2077-archive");
        root.NamedLoadOrders[0].Entries.Select(e => e.Id).Should().Equal("b.archive", "a.archive");
    }

    [Fact]
    public void CollectionsWithoutNamedLoadOrdersHaveNone()
    {
        const string json = """{ "info": { "author": "someone", "authorUrl": "", "name": "Test", "description": "", "domainName": "cyberpunk2077" }, "mods": [] }""";
        JsonSerializer.Deserialize<CollectionRoot>(json)!.NamedLoadOrders.Should().BeEmpty();
    }
}
