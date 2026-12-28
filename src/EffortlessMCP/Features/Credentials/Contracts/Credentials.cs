using EffortlessMCP.Shared;

namespace EffortlessMCP.Features.Credentials.Contracts;

/// <param name="Origin">The exact scheme, host and port that was shown when the secret was entered. It goes nowhere else.</param>
public sealed record StoredCredential(Secret Value, string Origin);

/// <summary>What the last test of a stored secret showed.</summary>
public sealed record SecretCheck(string Result, string? Code, string Message, string Tool, DateTimeOffset At);

public enum CredentialPurpose { None, BackendCall, StatusCheck }

/// <summary>Why a secret is asked for and where it will go. Only the step that sends a call may have the value.</summary>
/// <param name="Person">Whose own API account is meant. Null: the shared one.</param>
public sealed record CredentialUse(CredentialPurpose Purpose, string Destination, string? Person = null)
{
    public void Require(string reference, Action<string, string>? denied)
    {
        if (Purpose == CredentialPurpose.BackendCall && Destination.Length > 0) return;
        denied?.Invoke(reference, Purpose.ToString()); throw new CodedException("PERMISSION_DENIED", "A credential can be used only to send a call to its own destination.");
    }
}

public interface ICredentialSource
{
    /// <summary>Reads a secret for one call. Null when it is not set. Any other use is denied and written to the log.</summary>
    ValueTask<StoredCredential?> GetAsync(string organization, string project, string environment, string reference, CredentialUse use, CancellationToken ct);
    ValueTask<bool> IsSetAsync(string organization, string project, string environment, string reference, CancellationToken ct);
    /// <summary>The API refused the value. True when it came from a sign-in, so that the next call signs in again.</summary>
    bool Refused(string organization, string project, string environment, string reference, string? person) => false;
}
