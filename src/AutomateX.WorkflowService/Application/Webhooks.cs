using System.Security.Cryptography;
using MediatR;

namespace AutomateX.WorkflowService.Application;

/// <summary>Creates or replaces a webhook secret. The plaintext is returned only here.</summary>
public sealed record RotateWebhookSecretCommand(Guid WorkflowId) : IRequest<WebhookSecret>;

public sealed record WebhookSecret(string Secret);

/// <summary>Resolves a webhook path to its workflow id, or null when the path or secret is wrong.</summary>
public sealed record AuthenticateWebhookQuery(string Path, string Secret) : IRequest<Guid?>;

public sealed class RotateWebhookSecretHandler(IWorkflowRepository repository)
    : IRequestHandler<RotateWebhookSecretCommand, WebhookSecret>
{
    private const int SecretBytes = 32;

    public async Task<WebhookSecret> Handle(RotateWebhookSecretCommand command, CancellationToken ct)
    {
        var workflow = await repository.GetAsync(command.WorkflowId, ct);
        var secret = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(SecretBytes));
        workflow.SetWebhookSecret(secret);
        await repository.SaveChangesAsync(ct);
        return new WebhookSecret(secret);
    }
}

public sealed class AuthenticateWebhookHandler(IWorkflowRepository repository)
    : IRequestHandler<AuthenticateWebhookQuery, Guid?>
{
    public async Task<Guid?> Handle(AuthenticateWebhookQuery query, CancellationToken ct) =>
        await repository.FindByWebhookPathAsync(query.Path, ct) is { } workflow && workflow.VerifyWebhookSecret(query.Secret)
            ? workflow.Id
            : null;
}
