using System.Text.Json;
using ModHostingMcp.Adapters.NexusMods;
using Xunit;

namespace ModHostingMcp.Tests;

public sealed class NexusFileVersionRequestTests
{
    [Fact]
    public void UnsetFlags_AreLeftOut_SoNexusKeepsTheFileSettings()
    {
        var json = JsonSerializer.Serialize(new NexusCreateModFileVersionRequest
        {
            UploadId = "up-1",
            Name = "Main file",
            Version = "1.3.0",
            FileCategory = "main"
        });

        Assert.DoesNotContain("primary_mod_manager_download", json);
        Assert.DoesNotContain("allow_mod_manager_download", json);
        Assert.DoesNotContain("show_requirements_pop_up", json);
        Assert.DoesNotContain("description", json);
        Assert.Contains("\"update_mod_version\":true", json);
    }

    [Fact]
    public void SetFlags_AreSent()
    {
        var json = JsonSerializer.Serialize(new NexusCreateModFileVersionRequest
        {
            UploadId = "up-1",
            Name = "Main file",
            Version = "1.3.0",
            FileCategory = "main",
            Description = "Installer",
            PrimaryModManagerDownload = true,
            AllowModManagerDownload = false
        });

        Assert.Contains("\"primary_mod_manager_download\":true", json);
        Assert.Contains("\"allow_mod_manager_download\":false", json);
        Assert.Contains("\"description\":\"Installer\"", json);
    }
}
