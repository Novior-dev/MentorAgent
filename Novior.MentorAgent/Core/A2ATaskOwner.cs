using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using A2A;

namespace Novior.MentorAgent.Core;

/// <summary>
/// Whose an A2A task is (BUG-322). The owner is written in the task's own metadata when the task is created, so it is
/// saved with the task's first state, is there wherever the task is kept — a host's own <see cref="ITaskStore"/>
/// included — and goes when the task goes.
///
/// <para>
/// A task started by nobody signed in, or by a caller whose principal carries no id, has no owner: two such callers
/// cannot be told apart. It is read by its id, which is random and given only to the caller that started it, and is
/// listed to nobody.
/// </para>
/// </summary>
internal static class A2ATaskOwner
{
    /// <summary>The metadata key of a task that says whose it is.</summary>
    internal const string MetadataKey = "mentoragent.owner";

    /// <summary>
    /// The caller as a task names it, or <see langword="null"/> when it is not signed in or carries no id: a fingerprint
    /// of the claim <see cref="MentorUserKey"/> knows the user by, of who issued it and of its value. The issuer,
    /// because two of them may number their users alike; a fingerprint, because the id is often an e-mail address and
    /// a task is kept, and sent, as it is. A renewed token gives the same one.
    /// </summary>
    internal static string? Of(ClaimsPrincipal? principal)
    {
        if (MentorUserKey.Find(principal) is not { } key) return null;

        var type = key.Claim switch
        {
            "nameid" => ClaimTypes.NameIdentifier,
            "name"   => (principal!.Identity as ClaimsIdentity)?.NameClaimType ?? ClaimTypes.Name,
            _        => key.Claim,
        };
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(
            string.Join('\n', key.Claim, principal!.FindFirst(type)?.Issuer, key.Value))));
    }

    /// <summary>
    /// The owner <paramref name="task"/> names, or <see langword="null"/> when it has none. A value that is not a text —
    /// not written here — is an owner nobody is.
    /// </summary>
    internal static string? OfTask(AgentTask? task)
        => task?.Metadata is { } metadata && metadata.TryGetValue(MetadataKey, out var owner)
            ? owner.ValueKind == JsonValueKind.String ? owner.GetString() : string.Empty
            : null;

    /// <summary>The metadata of a task that <paramref name="caller"/> starts.</summary>
    internal static Dictionary<string, JsonElement>? MetadataFor(ClaimsPrincipal? caller)
        => Of(caller) is { } owner ? new() { [MetadataKey] = JsonSerializer.SerializeToElement(owner) } : null;
}
