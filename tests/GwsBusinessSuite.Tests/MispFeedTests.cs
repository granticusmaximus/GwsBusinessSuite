using System.Text.Json;
using FluentAssertions;
using GwsBusinessSuite.Application.ThreatIntel;
using GwsBusinessSuite.Infrastructure.Services;

namespace GwsBusinessSuite.Tests;

// CIRCL's MISP OSINT feed in Threat Intelligence's Signals stream (04-12-26).
public sealed class MispFeedTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 4, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void ParseManifest_ReadsRecentEventsWithActorsMalwareAndTechniques()
    {
        var recent = Now.AddDays(-1).ToUnixTimeSeconds();
        var old = Now.AddDays(-400).ToUnixTimeSeconds();
        var json = $$"""
            {
              "5b773e07-e694-458b-b99c-27f30a016219": { "info": "Turla Outlook White Paper", "timestamp": "{{recent}}", "threat_level_id": "1",
                "Tag": [ { "name": "misp-galaxy:threat-actor=\"Turla Group\"" }, { "name": "tlp:white" },
                         { "name": "misp-galaxy:mitre-attack-pattern=\"Email Collection\"" },
                         { "name": "misp-galaxy:mitre-enterprise-attack-attack-pattern=\"Email Collection - T1114\"" },
                         { "name": "misp-galaxy:mitre-malware=\"Kazuar - S0265\"" } ] },
              "ea593018-b2e9-4e7e-8da9-cc20a751e3f6": { "info": "Old report", "timestamp": "{{old}}", "threat_level_id": "2", "Tag": [] },
              "not-a-guid": { "info": "x", "timestamp": "{{recent}}" }
            }
            """;
        using var doc = JsonDocument.Parse(json);

        var e = MispFeedService.ParseManifest(doc.RootElement, Now).Should().ContainSingle().Subject;

        e.Info.Should().Be("Turla Outlook White Paper");
        e.ThreatLevelName.Should().Be("High");
        e.Actors.Should().Equal("Turla Group");
        e.Malware.Should().Equal("Kazuar");
        e.Techniques.Should().Equal("Email Collection (T1114)");
        ThreatSignalStream.MispDetail(e).Should().Be("Actors: Turla Group · Malware: Kazuar · ATT&CK: Email Collection (T1114) · Threat level high");
    }

    [Fact]
    public void ParseEvent_KeepsOnlyAttributesFlaggedForDetection()
    {
        const string json = """
            { "Event": {
              "Attribute": [ { "type": "ip-dst|port", "value": "45.133.1.20|443", "to_ids": true },
                             { "type": "comment", "value": "evil.example", "to_ids": false } ],
              "Object": [ { "name": "network-socket", "Attribute": [ { "type": "ip-dst", "value": "8.8.8.8", "to_ids": false } ] },
                          { "name": "file", "Attribute": [ { "type": "md5", "value": "9c44bc9373377831c45dd0ac2661a28e", "to_ids": true },
                                                           { "type": "domain", "value": "service.systemsvcs.com", "to_ids": true },
                                                           { "type": "domain", "value": "service.systemsvcs.com", "to_ids": true } ] } ] } }
            """;
        using var doc = JsonDocument.Parse(json);

        MispFeedService.ParseEvent(doc.RootElement).Select(i => (i.Kind, i.Value)).Should().Equal(
            (IndicatorKind.IpAddress, "45.133.1.20"),
            (IndicatorKind.Md5, "9c44bc9373377831c45dd0ac2661a28e"),
            (IndicatorKind.Domain, "service.systemsvcs.com"));
    }

    [Fact]
    public void Stream_AddsEventsAsSignalsThatLoadTheirIndicators()
    {
        var id = Guid.NewGuid();
        var signal = ThreatSignalStream.Build(new ThreatSignalInputs([], [], [], [], [], [], [],
            Misp: [new MispEvent(id, "Report", Now, 2, [], [], [])])).Should().ContainSingle().Subject;

        signal.Source.Should().Be(ThreatSignalSource.Misp);
        signal.MispEventId.Should().Be(id);
        signal.Severity.Should().Be(ThreatSignalSeverity.Info);
        ThreatSignalStream.InAll(signal).Should().BeTrue();
    }
}
