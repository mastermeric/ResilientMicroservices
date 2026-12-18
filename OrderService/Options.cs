using System.ComponentModel.DataAnnotations;
using Microsoft.Extensions.Options;

namespace OrderService;

/// <summary>Where the downstream services live (section "Services"). Validated at startup.</summary>
public sealed class DownstreamOptions
{
    public const string SectionName = "Services";

    [Required, ValidateObjectMembers]
    public ServiceEndpoint Customer { get; set; } = new();

    [Required, ValidateObjectMembers]
    public ServiceEndpoint Notification { get; set; } = new();
}

public sealed class ServiceEndpoint
{
    [Required, Url]
    public string BaseUrl { get; set; } = string.Empty;

    public Uri BaseUri => new(BaseUrl.EndsWith('/') ? BaseUrl : BaseUrl + "/");
}
