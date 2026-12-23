namespace Deployer.Core;

/// <summary>The request was understood but is not acceptable. The API turns this into a 400 listing the errors.</summary>
public sealed class ValidationFailedException(IReadOnlyList<string> errors) : Exception(string.Join(" ", errors))
{
    public ValidationFailedException(string error) : this([error]) { }

    public IReadOnlyList<string> Errors { get; } = errors;
}

/// <summary>The API turns this into a 404.</summary>
public sealed class NotFoundException(string what) : Exception($"{what} was not found.");
