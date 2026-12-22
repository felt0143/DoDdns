using System.Text.Json.Serialization;

namespace DoDdns.Data;
internal record DomainRecordsResponse(
    [property: JsonPropertyName("domain_records")] List<DomainRecord> DomainRecords,
    [property: JsonPropertyName("links")] PaginationLinks? Links);

internal record PaginationLinks([property: JsonPropertyName("pages")] PaginationPages? Pages);

internal record PaginationPages([property: JsonPropertyName("next")] string? Next);
