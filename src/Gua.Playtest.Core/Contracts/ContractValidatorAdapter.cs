namespace Gua.Playtest.Core.Contracts;

/// <summary>The foundation validation port accepts an explicit path for Playtest contracts.</summary>
public sealed class ContractValidatorAdapter : IStaticValidator
{
    private readonly StaticContractValidator validator;
    private readonly Action<ValidationDiagnostics>? receiveDiagnostics;
    public ContractValidatorAdapter(StaticContractValidator validator) => this.validator = validator;
    public ContractValidatorAdapter(StaticContractValidator validator, Action<ValidationDiagnostics> receiveDiagnostics)
        : this(validator) => this.receiveDiagnostics = receiveDiagnostics;
    public ContractValidatorAdapter(IEnumerable<string> allowedRoots)
    {
        try { validator = new(allowedRoots); }
        catch (ContractException) { throw new ArgumentException("InvalidAllowedRoots"); }
    }
    public async ValueTask<ValidationResult> ValidateAsync(string document, CancellationToken cancellationToken)
    {
        if (receiveDiagnostics is null) return ToResult(await validator.ValidateFileAsync(document, cancellationToken));
        var (result, details) = await validator.DiagnoseFileAsync(document, cancellationToken);
        receiveDiagnostics(details);
        return result;
    }

    internal static ValidationResult ToResult(StaticValidationReport report) =>
        new(report.IsValid ? ValidationStatus.Valid : report.Code == "Interrupted" ? ValidationStatus.Interrupted : ValidationStatus.Invalid, report.Code)
        { Pointer = report.Pointer };
}
