using Microsoft.Extensions.Options;

namespace ForgeFleet.Integrations;

/// <summary>
/// Fails host construction when the GitHub integration is enabled but incomplete, naming every coordinate that is
/// wrong. It is an <see cref="IValidateOptions{TOptions}"/> rather than a predicate on the options builder because a
/// startup failure has to say what to set; a fixed string cannot.
/// </summary>
/// <remarks>
/// Validation reads the options the host actually resolved, so it runs after every configuration source has been
/// applied — including the ones a test adds after the host begins building. SPEC §19.
/// </remarks>
public sealed class GitHubIntegrationOptionsValidator : IValidateOptions<GitHubIntegrationOptions>
{
    public ValidateOptionsResult Validate(string? name, GitHubIntegrationOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        var problems = options.Validate();
        return problems.Count == 0
            ? ValidateOptionsResult.Success
            : ValidateOptionsResult.Fail(problems);
    }
}
