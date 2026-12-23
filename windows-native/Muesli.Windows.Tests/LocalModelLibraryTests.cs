using LLama;

namespace Muesli.Windows.Tests;

/// <summary>The MCP SDK raises packages LLamaSharp was built against. A type that no longer fits them fails here, not on a user's PC.</summary>
public sealed class LocalModelLibraryTests
{
    [Fact]
    public void EveryLLamaSharpTypeLoadsWithTheShippedPackages() => Assert.NotEmpty(typeof(LLamaWeights).Assembly.GetTypes());
}
