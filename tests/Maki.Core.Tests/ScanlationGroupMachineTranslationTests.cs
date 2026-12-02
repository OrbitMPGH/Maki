using Maki.Core.Sources;

namespace Maki.Core.Tests;

/// <summary>Machine translation read off a group's name, as AIO's classify_mtl reads it.</summary>
public class ScanlationGroupMachineTranslationTests
{
    [Theory]
    [InlineData("MTL Scans")]
    [InlineData("mtl-scans")]
    [InlineData("Machine Translations Inc")]
    [InlineData("MachineTranslated")]
    [InlineData("Google Translate Team")]
    [InlineData("DeepL Crew")]
    [InlineData("Papago")]
    [InlineData("ChatGPT Scans")]
    [InlineData("GPT-4 Translations")]
    [InlineData("Auto Translated")]
    [InlineData("Translated by AI")]
    [InlineData("AI Translations")]
    [InlineData("AI_TL")]
    [InlineData("Team AI-tl")]
    public void Confirmed(string name) =>
        Assert.Equal(MachineTranslation.Confirmed, ScanlationGroupMachineTranslation.OfName(name));

    [Theory]
    [InlineData("Neural Scans")]
    [InlineData("Release Bot")]
    [InlineData("AI Scans")]
    [InlineData("Team AI")]
    public void Suspect(string name) =>
        Assert.Equal(MachineTranslation.Suspect, ScanlationGroupMachineTranslation.OfName(name));

    [Theory]
    [InlineData("Aiden Scans")]
    [InlineData("Rainbow Ai")]
    [InlineData("Aiko TL")]
    [InlineData("Ai Translations")]
    [InlineData("Formatl")]
    [InlineData("Botan Scans")]
    [InlineData("Machine Doll Translations")]
    [InlineData("Paper Lantern")]
    [InlineData("")]
    [InlineData(null)]
    public void Not_flagged(string? name) =>
        Assert.Equal(MachineTranslation.None, ScanlationGroupMachineTranslation.OfName(name));

    [Fact]
    public void A_joint_credit_takes_its_best_member()
    {
        Assert.Equal(MachineTranslation.None, ScanlationGroupMachineTranslation.Of("MTL Scans, Paper Lantern"));
        Assert.Equal(MachineTranslation.Suspect, ScanlationGroupMachineTranslation.Of("MTL Scans, Release Bot"));
        Assert.Equal(MachineTranslation.Confirmed, ScanlationGroupMachineTranslation.Of("MTL Scans"));
        Assert.Equal(MachineTranslation.None, ScanlationGroupMachineTranslation.Of(null));
    }
}
