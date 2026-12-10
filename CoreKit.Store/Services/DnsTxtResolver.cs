using CoreKit.Store.Contracts;
using DnsClient;

namespace CoreKit.Store.Services;

/// <summary>
/// The production <see cref="IDomainTxtResolver"/> (completion program,
/// A5b): real DNS TXT lookups through DnsClient (MichaCo/DnsClient.NET —
/// free, open-source, no API keys, no third-party service: the queries
/// go to the system's configured resolvers directly). Each TXT
/// record's character-strings are concatenated per RFC 1035 §3.3.14
/// (a record's value is the join of its strings) and returned as one
/// string per record, so the service's exact-match comparison sees the
/// value the domain owner actually published.
///
/// Failure posture: a DNS transport failure (timeout, SERVFAIL, no
/// reachable resolver) THROWS out of the DnsClient query and propagates
/// — the service maps it to store.domain_dns_unreachable, never to
/// "not verified". A name with no TXT records answers an empty list
/// (that IS "proof absent"). Timeouts are bounded (5s, one retry) so a
/// dead resolver cannot hang a verify request.
/// </summary>
public sealed class DnsTxtResolver : IDomainTxtResolver
{
    private readonly LookupClient _client = new(new LookupClientOptions
    {
        Timeout = TimeSpan.FromSeconds(5),
        Retries = 1,
        ThrowDnsErrors = false
    });

    public async Task<IReadOnlyList<string>> GetTxtRecordsAsync(string recordName, CancellationToken ct = default)
    {
        var result = await _client.QueryAsync(recordName, QueryType.TXT, QueryClass.IN, ct);
        if (result.HasError)
            throw new InvalidOperationException($"DNS TXT lookup for '{recordName}' failed: {result.ErrorMessage}");
        return result.Answers.TxtRecords()
            .Select(record => string.Concat(record.Text))
            .ToArray();
    }
}
