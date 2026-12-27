using ArtSpark.Agent.Configuration;
using ArtSpark.Agent.Personas;
using ArtSpark.Agent.Services;
using Microsoft.Extensions.Logging.Abstractions;

namespace ArtSpark.Tests.Agent.Services;

/// <summary>The loader falls back without failing, so check that the site's own prompt files are really used.</summary>
public class ShippedPromptTests
{
    [Theory]
    [InlineData(ChatPersona.Artwork)]
    [InlineData(ChatPersona.Artist)]
    [InlineData(ChatPersona.Curator)]
    [InlineData(ChatPersona.Historian)]
    public async Task PromptFileIsShippedAndValid(ChatPersona persona)
    {
        var options = new PromptOptions { DataPath = Path.Combine(AppContext.BaseDirectory, "prompts", "agents") };
        var loader = new PromptLoader(Microsoft.Extensions.Options.Options.Create(options), NullLogger<PromptLoader>.Instance);

        var prompt = await loader.GetPromptAsync(persona);

        Assert.False(prompt.IsFallback);
    }
}
