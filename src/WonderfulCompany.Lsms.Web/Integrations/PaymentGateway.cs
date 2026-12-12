using System.Collections.Concurrent;

namespace WonderfulCompany.Lsms.Web.Integrations;

public record PaymentChargeRequest(
    string PaymentToken,
    decimal Amount,
    string Currency,
    string IdempotencyKey,
    string Description);

public record PaymentGatewayResult(
    bool Succeeded,
    string? GatewayReferenceId,
    string Message);

public interface IPaymentGateway
{
    Task<PaymentGatewayResult> ChargeAsync(PaymentChargeRequest request, CancellationToken ct = default);
    Task<PaymentGatewayResult> RefundAsync(string originalGatewayReferenceId, decimal amount, string idempotencyKey, CancellationToken ct = default);
}

/// <summary>
/// Simulated PCI-DSS compliant tokenized payment gateway adapter (SW-01, DC-03, NFR-S5, NFR-R2).
/// Never receives or stores raw card numbers/CVVs — only client-generated tokens.
/// Tokens prefixed with "tok_decline" deterministically simulate a gateway decline for testing/demos.
/// </summary>
public sealed class SimulatedPaymentGateway : IPaymentGateway
{
    private readonly ConcurrentDictionary<string, PaymentGatewayResult> _idempotencyStore = new(StringComparer.Ordinal);

    public Task<PaymentGatewayResult> ChargeAsync(PaymentChargeRequest request, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(request.PaymentToken) || !request.PaymentToken.StartsWith("tok_", StringComparison.OrdinalIgnoreCase))
        {
            return Task.FromResult(new PaymentGatewayResult(false, null, "Invalid payment token. Card must be tokenized before submission (PCI-DSS)."));
        }

        if (request.Amount <= 0)
        {
            return Task.FromResult(new PaymentGatewayResult(false, null, "Payment amount must be greater than $0.00."));
        }

        var result = _idempotencyStore.GetOrAdd(request.IdempotencyKey, _ =>
        {
            if (request.PaymentToken.StartsWith("tok_decline", StringComparison.OrdinalIgnoreCase))
            {
                return new PaymentGatewayResult(false, null, "Payment declined by card issuer (simulated decline token). Please update your payment method.");
            }

            var refId = $"gw_chg_{Guid.NewGuid().ToString("N")[..12]}";
            return new PaymentGatewayResult(true, refId, "Payment authorized and captured.");
        });

        return Task.FromResult(result);
    }

    public Task<PaymentGatewayResult> RefundAsync(string originalGatewayReferenceId, decimal amount, string idempotencyKey, CancellationToken ct = default)
    {
        if (amount <= 0)
        {
            return Task.FromResult(new PaymentGatewayResult(false, null, "Refund amount must be greater than $0.00."));
        }

        var result = _idempotencyStore.GetOrAdd("refund:" + idempotencyKey, _ =>
        {
            var refId = $"gw_ref_{Guid.NewGuid().ToString("N")[..12]}";
            return new PaymentGatewayResult(true, refId, $"Refund of {amount:C} processed against {originalGatewayReferenceId}.");
        });

        return Task.FromResult(result);
    }
}
