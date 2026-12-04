namespace ForgeFleet.ControlPlane;

public sealed class GatewayOptions
{
    public const string SectionName = "LlmGateway";

    public bool Enabled { get; set; }
    public string? BaseUrl { get; set; }
    public string? OperatorToken { get; set; }
}
