using System.Text.Json.Serialization;

namespace Orchestrator.Models;

/// <summary>
/// Request to inject SSH key into VM
/// </summary>
public class InjectSshKeyRequest
{
    public string PublicKey { get; set; } = "";
    public string Username { get; set; } = "root";
    public bool Temporary { get; set; } = true;
}
