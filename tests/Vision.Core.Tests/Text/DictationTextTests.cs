using Vision.Core;

namespace Vision.Core.Tests.Text;

/// <summary>Voice input's text work: merging the recognizer's results, typing them at the caret, the spoken "send it", and
/// markdown made speakable for read-aloud. (Ported from Vision for macOS's DictationTextTests.)</summary>
public sealed class DictationTextTests
{
    // MARK: Merging results

    [Fact]
    public void PartialResultsReplaceEachOtherWithinAPhrase()
    {
        var transcript = new DictationTranscript();
        transcript.Apply("fix the", 1, false);
        transcript.Apply("fix the bug", 1, false);
        transcript.Apply("Fix the bug in the parser", 1, false);
        Assert.Equal("Fix the bug in the parser", transcript.Text);
    }

    [Fact]
    public void RevisionsKeepOnlyTheLatestWording()
    {
        var transcript = new DictationTranscript();
        transcript.Apply("I want to", 1, false);
        transcript.Apply("I wanted two", 1, false);
        transcript.Apply("I wanted to", 1, true);
        Assert.Equal("I wanted to", transcript.Text);
    }

    [Fact]
    public void PhrasesJoinInOrderEvenWhenAFinalArrivesLate()
    {
        var transcript = new DictationTranscript();
        transcript.Apply("first part", 1, false);
        transcript.Apply("second", 2, false);
        transcript.Apply("First part of it.", 1, true);
        transcript.Apply("Second part.", 2, false);
        Assert.Equal("First part of it. Second part.", transcript.Text);
    }

    [Fact]
    public void AFinishedPhraseIgnoresStrayResults()
    {
        var transcript = new DictationTranscript();
        transcript.Apply("Done here.", 1, true);
        transcript.Apply("", 1, false);
        Assert.Equal("Done here.", transcript.Text);
    }

    [Fact]
    public void APhraseThatStartsOverAfterAPauseKeepsWhatItHad()
    {
        var transcript = new DictationTranscript();
        transcript.Apply("Open the settings file and look at the timeout", 1, false);
        transcript.Apply("Then", 1, false);
        transcript.Apply("Then raise it", 1, false);
        Assert.Equal("Open the settings file and look at the timeout Then raise it", transcript.Text);
    }

    [Fact]
    public void WithoutRestartDetectionAFinalReplacesAVeryDifferentGuess()
    {
        // Windows: each phrase has its own number, and its final result may differ a lot from the last guess.
        var transcript = new DictationTranscript { DetectsRestarts = false };
        transcript.Apply("to the store and then some more things", 1, false);
        transcript.Apply("Go to the store.", 1, true);
        Assert.Equal("Go to the store.", transcript.Text);
    }

    [Fact]
    public void StartingOverNeedsAMuchShorterDifferentText()
    {
        Assert.False(DictationTranscript.StartsOver("I want to go", "I wanted"));
        Assert.False(DictationTranscript.StartsOver("hello there", "hello"));
        Assert.True(DictationTranscript.StartsOver("a long sentence about many things", "Next"));
        Assert.False(DictationTranscript.StartsOver("", "anything"));
        // A fresh start that happens to begin with the same word is still a fresh start.
        Assert.True(DictationTranscript.StartsOver("I want to build an app that tracks habits.", "I also"));
        // A short text cut back to its first word is a revision.
        Assert.False(DictationTranscript.StartsOver("Fix that", "Fix"));
    }

    [Fact]
    public void APauseThenTheSameFirstWordKeepsTheEarlierSentence()
    {
        var transcript = new DictationTranscript();
        transcript.Apply("I want to build an app that tracks habits.", 1, false);
        transcript.Apply("I", 1, false);
        transcript.Apply("I also want reminders", 1, false);
        Assert.Equal("I want to build an app that tracks habits. I also want reminders", transcript.Text);
    }

    [Fact]
    public void EmptyResultsAddNothing()
    {
        var transcript = new DictationTranscript();
        transcript.Apply("  ", 1, false);
        Assert.True(transcript.IsEmpty);
        transcript.Apply("hello", 2, false);
        Assert.Equal("hello", transcript.Text);
    }

    // MARK: At the caret

    [Fact]
    public void ASpaceSeparatesDictationFromTypedWords()
    {
        Assert.Equal(" then run it", DictationInsertion.Spaced("then run it", 's'));
        Assert.Equal("then run it", DictationInsertion.Spaced("then run it", ' '));
        Assert.Equal("then run it", DictationInsertion.Spaced("then run it", '\n'));
        Assert.Equal("then run it", DictationInsertion.Spaced("then run it", null));
        Assert.Equal(", please", DictationInsertion.Spaced(", please", 's'));
        Assert.Equal("quoted", DictationInsertion.Spaced("quoted", '('));
        Assert.Equal("", DictationInsertion.Spaced("", 's'));
    }

    [Fact]
    public void ASpaceKeepsDictationOffTheWordAfterIt()
    {
        Assert.True(DictationInsertion.NeedsSpaceAfter("quickly", 'a'));
        Assert.True(DictationInsertion.NeedsSpaceAfter("tests.", '7'));
        Assert.False(DictationInsertion.NeedsSpaceAfter("quickly", ' '));
        Assert.False(DictationInsertion.NeedsSpaceAfter("quickly", '.'));
        Assert.False(DictationInsertion.NeedsSpaceAfter("quickly", null));
        Assert.False(DictationInsertion.NeedsSpaceAfter("", 'a'));
        Assert.False(DictationInsertion.NeedsSpaceAfter("(", 'a'));
    }

    [Fact]
    public void TheRemainderAfterAnEditIsWhatWasntWrittenYet()
    {
        Assert.Equal("one two three", DictationInsertion.Remainder("one two three", ""));
        Assert.Equal("three", DictationInsertion.Remainder("one two three", "one two"));
        // The recognizer revised the last word already written: carry on with that word whole.
        Assert.Equal("too three", DictationInsertion.Remainder("one too three", "one two"));
        // Punctuation that came with a word already written goes with it.
        Assert.Equal("three", DictationInsertion.Remainder("one two, three", "one two."));
        Assert.Equal("", DictationInsertion.Remainder("one two", "one two"));
        // The recognizer took words back: nothing new.
        Assert.Equal("", DictationInsertion.Remainder("one two", "one two three"));
        // A word still being heard ("pars") comes out whole once it's known.
        Assert.Equal("parser", DictationInsertion.Remainder("fix the parser", "fix the pars"));
    }

    [Fact]
    public void AFinalResultMatchesItsGuessWhateverItsCaseAndPunctuation()
    {
        // Windows guesses in lowercase without punctuation; the phrase's final result is capitalised and punctuated.
        Assert.Equal("", DictationInsertion.Remainder("Fix the parser.", "fix the parser"));
        Assert.Equal("Then run the tests.", DictationInsertion.Remainder("Fix the parser. Then run the tests.", "fix the parser"));
        Assert.Equal("", DictationInsertion.Remainder("I don't know.", "i dont know"));
        // A dash or other stray punctuation between words doesn't count as a word.
        Assert.Equal("", DictationInsertion.Remainder("Fix it now", "fix it — now"));
        // A number the final writes as digits is new from there on.
        Assert.Equal("$25.", DictationInsertion.Remainder("It costs $25.", "it costs twenty five"));
    }

    [Fact]
    public void GuessesAreReplacedInPlaceNotAppendedTwice()
    {
        var box = "Please ";
        var typing = new DictationTyping(box, box.Length);
        foreach (var heard in new[] { "fix", "fix the", "fix the bug", "Fix the bug in the parser." })
            box = Apply(box, typing.Show(box, box.Length, heard));
        Assert.Equal("Please Fix the bug in the parser.", box);
        // The same words again change nothing.
        Assert.Null(typing.Show(box, box.Length, "Fix the bug in the parser."));
    }

    [Fact]
    public void DictationGoesInAtTheCaretWithASpace()
    {
        var box = "Run the testsand report";
        var typing = new DictationTyping(box, "Run the tests".Length);
        var edit = typing.Show(box, 0, "quickly");
        // A space each side; the caret goes after the words, before the space that keeps them off "and".
        Assert.Equal(new DictationEdit(13, 0, " quickly ", 21), edit);
        box = Apply(box, edit);
        Assert.Equal("Run the tests quickly and report", box);
        Assert.Equal("Run the tests quickly enough and report", Apply(box, typing.Show(box, 21, "quickly enough")));
    }

    [Fact]
    public void DictationReplacesTheSelection()
    {
        var box = "Rename OLD to new";
        var typing = new DictationTyping(box, 7, 3);
        Assert.Equal("Rename the class to new", Apply(box, typing.Show(box, 7, "the class")));
    }

    [Fact]
    public void AnEditUnderneathKeepsWhatWasTypedAndCarriesOnAtTheCaret()
    {
        var box = "";
        var typing = new DictationTyping(box, 0);
        box = Apply(box, typing.Show(box, 0, "one two"));
        // The person typed in front of the dictated words: they stay, and the next words go at the caret (the end).
        box = "Hi " + box;
        box = Apply(box, typing.Show(box, box.Length, "one two three"));
        Assert.Equal("Hi one two three", box);
    }

    [Fact]
    public void AnEditWhileAGuessIsShowingDoesntTypeThePhraseTwice()
    {
        // The guess "fix the parser" is in; the person clicks after "fix the " and types "XML "; then the phrase's final
        // result arrives capitalised and punctuated, and a second phrase follows.
        var box = "";
        var typing = new DictationTyping(box, 0);
        box = Apply(box, typing.Show(box, 0, "fix the"));
        box = Apply(box, typing.Show(box, box.Length, "fix the parser"));
        Assert.Equal("fix the parser", box);
        box = box.Insert(8, "XML ");
        var caret = 12;
        box = Apply(box, typing.Show(box, caret, "Fix the parser."));
        Assert.Equal("fix the XML parser", box);
        box = Apply(box, typing.Show(box, caret, "Fix the parser. Then run the tests."));
        Assert.Equal("fix the XML Then run the tests. parser", box);
    }

    [Fact]
    public void AnEditBeforeTheFirstWordsMovesThemToTheCaret()
    {
        // Listening starts after "i dont"; before anything is heard the box is corrected to "I don't" (one longer).
        var box = "i dont";
        var typing = new DictationTyping(box, box.Length);
        box = "I don't";
        box = Apply(box, typing.Show(box, box.Length, "know"));
        Assert.Equal("I don't know", box);
    }

    [Fact]
    public void TypingInFrontBeforeTheFirstWordsCarriesOnAtTheCaret()
    {
        // Listening starts at the end of "hello"; the person presses Home and types "Oh ", then speaks.
        var box = "hello";
        var typing = new DictationTyping(box, box.Length);
        box = "Oh hello";
        box = Apply(box, typing.Show(box, 3, "world"));
        Assert.Equal("Oh world hello", box);
    }

    [Fact]
    public void TheWholeDictationIsOneEditOfTheTextItStartedOn()
    {
        var box = "Rename OLD to new";
        var typing = new DictationTyping(box, 7, 3);
        foreach (var heard in new[] { "the", "the class", "The class" })
        {
            box = Apply(box, typing.Show(box, 7, heard));
            Assert.True(typing.IsCurrent(box));
        }
        Assert.Equal("Rename OLD to new", typing.Original);
        var whole = typing.Whole;
        Assert.Equal(new DictationEdit(7, 3, "The class", 16), whole);
        Assert.Equal(box, Apply(typing.Original, whole));
        // Typed into since: not one edit any more.
        Assert.False(typing.IsCurrent(box + "!"));
        typing.Show(box + "!", box.Length + 1, "The class");
        Assert.Null(typing.Whole);
    }

    [Fact]
    public void ABoxThatIsClearedStartsAfreshAtTheCaret()
    {
        var box = "";
        var typing = new DictationTyping(box, 0);
        box = Apply(box, typing.Show(box, 0, "first words"));
        box = "";
        box = Apply(box, typing.Show(box, 0, "first words and more"));
        Assert.Equal("and more", box);
    }

    private static string Apply(string box, DictationEdit? edit) =>
        edit is { } e ? box.Remove(e.Start, e.Length).Insert(e.Start, e.Replacement) : box;

    // MARK: "Send it"

    [Fact]
    public void SendPhrasesAtTheEndAreStripped()
    {
        Assert.Equal("Fix the parser.", VoiceCommand.StrippingSend("Fix the parser. Send it."));
        Assert.Equal("fix the parser", VoiceCommand.StrippingSend("fix the parser send it"));
        Assert.Equal("Run the tests", VoiceCommand.StrippingSend("Run the tests, send it now!"));
        Assert.Equal("Write a summary", VoiceCommand.StrippingSend("Write a summary and send"));
        Assert.Equal("Explain this.", VoiceCommand.StrippingSend("Explain this. Send."));
        Assert.Equal("", VoiceCommand.StrippingSend("Send it"));
        Assert.Equal("", VoiceCommand.StrippingSend("send"));
    }

    [Fact]
    public void OrdinaryEndingsArentCommands()
    {
        Assert.Null(VoiceCommand.StrippingSend("Draft an email to send"));
        Assert.Null(VoiceCommand.StrippingSend("Please resend"));
        Assert.Null(VoiceCommand.StrippingSend("Send it to Sam tomorrow"));
        Assert.Null(VoiceCommand.StrippingSend("What does godsend mean"));
        Assert.Null(VoiceCommand.StrippingSend(""));
    }

    [Fact]
    public void SendItInsideASentenceIsntACommand()
    {
        Assert.Null(VoiceCommand.StrippingSend("Draft the reply but don't send it"));
        Assert.Null(VoiceCommand.StrippingSend("Draft the reply but don\u2019t send it."));
        Assert.Null(VoiceCommand.StrippingSend("Draft the reply. Do not send it"));
        Assert.Null(VoiceCommand.StrippingSend("I'll review it and then I will send it"));
        Assert.Null(VoiceCommand.StrippingSend("Remember to send it"));
        Assert.Null(VoiceCommand.StrippingSend("Check the wording before we send it now"));
        Assert.Null(VoiceCommand.StrippingSend("Don't send it"));
        // A command still is, after a full stop or a comma.
        Assert.Equal("Draft the reply. Don't.", VoiceCommand.StrippingSend("Draft the reply. Don't. Send it."));
        Assert.Equal("Fix the parser", VoiceCommand.StrippingSend("Fix the parser, send it"));
    }

    // MARK: Speaking markdown

    [Fact]
    public void CodeBlocksAreNotReadOut()
    {
        const string reply = "Here's the fix:\n\n```csharp\nvar x = 1;\nConsole.WriteLine(x);\n```\n\nThat's it.";
        Assert.Equal($"Here's the fix:\n\n{SpeechText.CodeBlockNote}\n\nThat's it.", SpeechText.Plain(reply));
    }

    [Fact]
    public void WindowsLineEndingsReadTheSame() =>
        Assert.Equal($"Before\n{SpeechText.CodeBlockNote}\nAfter", SpeechText.Plain("Before\r\n```\r\ncode\r\n```\r\nAfter"));

    [Fact]
    public void AnUnfinishedFenceDropsTheRest() =>
        Assert.Equal($"Start\n{SpeechText.CodeBlockNote}", SpeechText.Plain("Start\n```\ncode never closed"));

    [Fact]
    public void InlineMarkupIsReadAsWords()
    {
        Assert.Equal("Use bold and care with make test.", SpeechText.Plain("Use **bold** and *care* with `make test`."));
        Assert.Equal("See the docs or link.", SpeechText.Plain("See [the docs](https://example.com/docs) or https://example.com."));
        Assert.Equal("diagram shows it", SpeechText.Plain("![diagram](a.png) shows it"));
        Assert.Equal("Keep snake_case_names and 2*3*4 as they are", SpeechText.Plain("Keep snake_case_names and 2*3*4 as they are"));
        Assert.Equal("old new line", SpeechText.Plain("~~old~~ new <br> line"));
    }

    [Fact]
    public void StructureBecomesSentences()
    {
        const string reply = "## Summary\n- first point\n- [x] done item\n1. numbered\n> quoted\n\n---\n| Name | Size |\n|------|------|\n| a.txt | 3 KB |";
        Assert.Equal("Summary.\nfirst point\ndone item\nnumbered\nquoted\n\nName, Size.\na.txt, 3 KB.", SpeechText.Plain(reply));
    }

    [Fact]
    public void AReplyThatIsOnlyCodeSaysSo() =>
        Assert.Equal(SpeechText.CodeBlockNote, SpeechText.Plain("```\nls -la\n```"));
}
