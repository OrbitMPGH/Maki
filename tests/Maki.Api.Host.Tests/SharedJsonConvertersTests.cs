using System.Buffers;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.SignalR.Protocol;
namespace Maki.Api.Host.Tests;
[Collection(ConfigDirCollection.Name)]
public sealed class SharedJsonConvertersTests(ConfigDirCollection.SharedHostFixture shared) {
    private enum Phase { Waiting, Running }
    private sealed record Probe(Phase Phase, DateTime At, DateTime? MaybeAt);
    [Fact] public void The_hub_and_MVC_serialise_enums_and_datetimes_identically() {
        var factory = shared.Factory;
        var mvc = factory.Services.GetRequiredService<IOptions<JsonOptions>>().Value.JsonSerializerOptions;
        var hubOptions = factory.Services.GetRequiredService<IOptions<JsonHubProtocolOptions>>();
        var probe = new Probe(Phase.Running, new DateTime(2026, 10, 9, 12, 30, 0, DateTimeKind.Unspecified), Utc(2026, 10, 9, 12, 30, 0));
        var rest = JsonSerializer.Serialize(probe, mvc);
        var hub = JsonSerializer.Serialize(probe, hubOptions.Value.PayloadSerializerOptions);
        Equal(rest, hub);
        Contains("\"Running\"", hub);
        Contains("2026-10-09T12:30:00Z", hub);
        var buffer = new ArrayBufferWriter<byte>();
        new JsonHubProtocol(hubOptions).WriteMessage(new InvocationMessage("probe", [probe]), buffer);
        Contains(rest, UTF8.GetString(buffer.WrittenSpan));
    }
}
