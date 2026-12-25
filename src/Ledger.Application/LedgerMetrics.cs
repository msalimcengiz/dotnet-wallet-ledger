using System.Diagnostics.Metrics;

namespace Ledger.Application;

public sealed class LedgerMetrics
{
    public const string MeterName = "Ledger";
    private readonly Counter<long> _transfers;
    private readonly Counter<long> _retries;

    public LedgerMetrics(IMeterFactory factory)
    {
        var meter = factory.Create(MeterName);
        _transfers = meter.CreateCounter<long>("ledger.transfers", description: "Transfer requests by strategy and outcome.");
        _retries = meter.CreateCounter<long>("ledger.transfer.retries", description: "Transfer attempts repeated after a lost race.");
    }

    public void Transfer(TransferStrategy strategy, string outcome) =>
        _transfers.Add(1, new KeyValuePair<string, object?>("strategy", strategy.ToString()), new KeyValuePair<string, object?>("outcome", outcome));

    public void Retry(TransferStrategy strategy, string reason) =>
        _retries.Add(1, new KeyValuePair<string, object?>("strategy", strategy.ToString()), new KeyValuePair<string, object?>("reason", reason));
}
