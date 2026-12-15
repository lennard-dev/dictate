using Scribe.Core.Pipeline;

namespace Scribe.Core.Tests;

public class SpokenCommandsTests
{
    [Theory]
    [InlineData("Hallo Anna. Neue Zeile. Bis morgen.", "Hallo Anna.\nBis morgen.")]
    [InlineData("Hello Anna, new line, see you.", "Hello Anna\nsee you.")]
    [InlineData("Erstens. Neuer Absatz. Zweitens.", "Erstens.\n\nZweitens.")]
    [InlineData("Kommst du. Fragezeichen. Ich warte.", "Kommst du? Ich warte.")]
    [InlineData("Das ist richtig. Das ist falsch. Lösch das. Weiter.", "Das ist richtig. Weiter.")]
    [InlineData("Scratch that. Start here.", "Start here.")]
    [InlineData("Ich brauche eine neue Zeile in der Tabelle.", "Ich brauche eine neue Zeile in der Tabelle.")]
    [InlineData("Das ist der Punkt.", "Das ist der Punkt.")]
    [InlineData("Version 1.5 ist da.", "Version 1.5 ist da.")]
    [InlineData("", "")]
    public void Commands_standing_alone_act_and_everything_else_stays(string spoken, string expected) =>
        Assert.Equal(expected, SpokenCommands.Apply(spoken));
}
