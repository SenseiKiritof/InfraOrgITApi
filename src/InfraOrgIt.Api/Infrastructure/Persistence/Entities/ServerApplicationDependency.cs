namespace InfraOrgIt.Api.Infrastructure.Persistence.Entities;

public sealed class ServerApplicationDependency : EntityBase
{
    public int SourceServerApplicationId { get; set; }
    public string Url { get; set; } = "";
    public string? Description { get; set; }
    public ServerApplication? SourceServerApplication { get; set; }
}
