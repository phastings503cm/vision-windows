using Vision.Core;

namespace Vision.Core.Tests.Text;

/// <summary>Voice input's text work: merging the recognizer's results, spacing at the caret, the spoken "send it", and markdown
/// made speakable for read-aloud. Vision for macOS's DictationTextTests, case for case, then Windows' own (phrases that
/// arrive lowercase and bare before their final result, typing into a box that is edited meanwhile).</summary>
public sealed class DictationTextTests
{
    // MARK: Merging results

    [Fact]
    public void PartialResultsReplaceEachOtherWithinATask()
    {
        var transcript = new DictationTranscript();
        transcript.Apply("fix the", 1, isFinal: false);
        transcript.Apply("fix the bug", 1, isFinal: false);
        transcript.Apply("Fix the bug in the parser", 1, isFinal: false);
        Assert.Equal("Fix the bug in the parser", transcript.Text);
    }

    [Fact]
    public void RevisionsKeepOnlyTheLatestWording()
    {
        var transcript = new DictationTranscript();
        transcript.Apply("I want to", 1, isFinal: false);
        transcript.Apply("I wanted two", 1, isFinal: false);
        transcript.Apply("I wanted to", 1, isFinal: true);
        Assert.Equal("I wanted to", transcript.Text);
    }

    [Fact]
    public void TasksJoinInOrderEvenWhenAFinalArrivesLate()
    {
        var transcript = new DictationTranscript();
        transcript.Apply("first part", 1, isFinal: false);
        // A fresh recognition session starts and reports before the first one's final result lands.
        transcript.Apply("second", 2, isFinal: false);
        transcript.Apply("First part of it.", 1, isFinal: true);
        transcript.Apply("Second part.", 2, isFinal: false);
        Assert.Equal("First part of it. Second part.", transcript.Text);
    }

    [Fact]
    public void AFinishedTaskIgnoresStrayResults()
    {
        var transcript = new DictationTranscript();
        transcript.Apply("Done here.", 1, isFinal: true);
        transcript.Apply("", 1, isFinal: false);
        Assert.Equal("Done here.", transcript.Text);
    }

    [Fact]
    public void ATaskThatStartsOverAfterAPauseKeepsWhatItHad()
    {
        var transcript = new DictationTranscript();
        transcript.Apply("Open the settings file and look at the timeout", 1, isFinal: false);
        transcript.Apply("Then", 1, isFinal: false);
        transcript.Apply("Then raise it", 1, isFinal: false);
        Assert.Equal("Open the settings file and look at the timeout Then raise it", transcript.Text);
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
        transcript.Apply("I want to build an app that tracks habits.", 1, isFinal: false);
        transcript.Apply("I", 1, isFinal: false);
        transcript.Apply("I also want reminders", 1, isFinal: false);
        Assert.Equal("I want to build an app that tracks habits. I also want reminders", transcript.Text);
    }

    [Fact]
    public void EmptyResultsAddNothing()
    {
        var transcript = new DictationTranscript();
        transcript.Apply("  ", 1, isFinal: false);
        Assert.True(transcript.IsEmpty);
        transcript.Apply("hello", 2, isFinal: false);
        Assert.Equal("hello", transcript.Text);
    }

    [Fact]
    public void AWindowsPhraseGoesFromGuessesToItsFinalResultInPlace()
    {
        // Windows: guesses for a phrase, lowercase and bare, then the final result; the next phrase is a new number.
        var transcript = new DictationTranscript();
        transcript.Apply("open the", 1, isFinal: false);
        transcript.Apply("open the settings file", 1, isFinal: false);
        transcript.Apply("Open the settings file.", 1, isFinal: true);
        transcript.Apply("then", 2, isFinal: false);
        transcript.Apply("Then raise the timeout.", 2, isFinal: true);
        Assert.Equal("Open the settings file. Then raise the timeout.", transcript.Text);
        Assert.Equal([1, 2], transcript.Segments.Select(s => s.Generation));
        // A phrase rejected as noise (its final result empty) takes its guess away.
        transcript.Apply("um", 3, isFinal: false);
        transcript.Apply("", 3, isFinal: true);
        Assert.Equal("Open the settings file. Then raise the timeout.", transcript.Text);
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
    public void TheRemainderAfterAnEditIsWhatWasntWrittenYet()
    {
        Assert.Equal("one two three", DictationInsertion.Remainder("one two three", ""));
        Assert.Equal("three", DictationInsertion.Remainder("one two three", "one two"));
        // The recognizer revised the last word already written: carry on after what still agrees.
        Assert.Equal("too three", DictationInsertion.Remainder("one too three", "one two"));
        Assert.Equal(", three", DictationInsertion.Remainder("one two, three", "one two."));
        Assert.Equal("", DictationInsertion.Remainder("one two", "one two"));
    }

    [Fact]
    public void AFinalResultDoesntRepeatTheGuessesAlreadyWritten()
    {
        // Windows' guess was written, the box edited, then the final result came capitalised and punctuated.
        Assert.Equal(".", DictationInsertion.Remainder("Fix the parser.", "fix the parser"));
        Assert.Equal("?", DictationInsertion.Remainder("Hello world, how are you?", "hello world how are you"));
        Assert.Equal("Then more.", DictationInsertion.Remainder("Fix the parser. Then more.", "fix the parser."));
    }

    [Fact]
    public void WordsInFrontOfAWordGetASpaceAfter()
    {
        Assert.True(DictationInsertion.NeedsSpaceAfter(" quickly", 'a'));
        Assert.False(DictationInsertion.NeedsSpaceAfter(" quickly", ' '));
        Assert.False(DictationInsertion.NeedsSpaceAfter(" quickly", '.'));
        Assert.False(DictationInsertion.NeedsSpaceAfter(" quickly", null));
        Assert.False(DictationInsertion.NeedsSpaceAfter("", 'a'));
    }

    // MARK: Typing into a box

    [Fact]
    public void TypingGoesInAtTheCaretAndRevisesItself()
    {
        var typing = new DictationTyping("Fix the", 7);
        var first = typing.Show("Fix the", 7, "bug");
        Assert.Equal(new DictationEdit(7, 0, " bug", 11), first);
        var box = "Fix the bug";
        var second = typing.Show(box, 11, "bug in the parser");
        Assert.Equal(new DictationEdit(7, 4, " bug in the parser", 25), second);
        box = "Fix the bug in the parser";
        Assert.Null(typing.Show(box, 25, "bug in the parser"));
        Assert.True(typing.IsCurrent(box));
        Assert.Equal(new DictationEdit(7, 0, " bug in the parser", 25), typing.Whole);
    }

    [Fact]
    public void AnEditUnderneathCarriesOnAtTheCaret()
    {
        var typing = new DictationTyping("", 0);
        Assert.Equal(new DictationEdit(0, 0, "one two", 7), typing.Show("", 0, "one two"));
        // The person types over the end, leaving the caret after what they typed.
        Assert.Equal(new DictationEdit(10, 0, " three", 16), typing.Show("one twelve", 10, "one two three"));
        Assert.Null(typing.Whole); // the words went in at two places
        Assert.True(typing.Moved);
    }

    [Fact]
    public void TypingBeforeTheFirstWordsMovesTheAnchor()
    {
        var typing = new DictationTyping("abc", 3);
        // "d" typed after starting, before anything was heard: the words go after it, not in front of it.
        Assert.Equal(new DictationEdit(4, 0, " hello", 10), typing.Show("abcd", 4, "hello"));
    }

    [Fact]
    public void DictatingInFrontOfAWordKeepsASpaceBetween()
    {
        var typing = new DictationTyping("and report", 0);
        var edit = typing.Show("and report", 0, "quickly");
        Assert.Equal(new DictationEdit(0, 0, "quickly ", 7), edit);
        // The revision replaces its own words, space and all.
        Assert.Equal(new DictationEdit(0, 8, "quickly test ", 12), typing.Show("quickly and report", 7, "quickly test"));
    }

    [Fact]
    public void ASelectionIsReplacedByTheWords()
    {
        var typing = new DictationTyping("Fix the bug now", 8, 3);
        Assert.Equal(new DictationEdit(8, 3, "parser", 14), typing.Show("Fix the bug now", 8, "parser"));
    }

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
        Assert.Null(VoiceCommand.StrippingSend("Write it up and I will send it"));
        Assert.Null(VoiceCommand.StrippingSend("Remember to send it"));
        Assert.Null(VoiceCommand.StrippingSend("I’ll send it"));
        Assert.Equal("Draft the reply.", VoiceCommand.StrippingSend("Draft the reply. Send it."));
    }

    // MARK: Speaking markdown

    [Fact]
    public void CodeBlocksAreNotReadOut()
    {
        const string reply = "Here's the fix:\n\n```swift\nlet x = 1\nprint(x)\n```\n\nThat's it.";
        Assert.Equal($"Here's the fix:\n\n{SpeechText.CodeBlockNote}\n\nThat's it.", SpeechText.Plain(reply));
    }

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
    public void WindowsLineEndingsReadTheSame() =>
        Assert.Equal("One.\ntwo", SpeechText.Plain("# One\r\n- two\r\n"));

    // MARK: The numbers

    [Fact]
    public void TheListeningClockReadsMinutesAndSeconds()
    {
        Assert.Equal("0:00", DictationClock.Elapsed(0));
        Assert.Equal("1:05", DictationClock.Elapsed(65.4));
        Assert.Equal("0:00", DictationClock.Elapsed(-3));
    }

    [Fact]
    public void ThePauseIsKeptWithinItsRange()
    {
        Assert.Equal(2, DictationTiming.Silence(0));
        Assert.Equal(0.8, DictationTiming.Silence(0.5));
        Assert.Equal(6, DictationTiming.Silence(9));
        Assert.Equal(3, DictationTiming.Silence(3));
    }

    [Fact]
    public void TheMeterRisesAtOnceAndFallsGently()
    {
        Assert.Equal(1, DictationMeter.Level(1.0), 6);
        Assert.Equal(0, DictationMeter.Level(0), 6);
        Assert.Equal(0.5, DictationMeter.Level(Math.Pow(10, -27.5 / 20)), 6); // −27.5 dB is half way
        Assert.Equal(0.8, DictationMeter.Smooth(0.2, 0.8));                   // rises at once
        Assert.Equal(0.8 * 0.75 + 0.2 * 0.25, DictationMeter.Smooth(0.8, 0.2), 9); // falls a quarter of the way
        Assert.Equal(3, DictationMeter.BarHeight(0, 2));
        Assert.Equal(14, DictationMeter.BarHeight(1, 2));
        Assert.Equal(3 + 11 * 0.55 * 1.25 * 0.5, DictationMeter.BarHeight(0.5, 0), 9);
    }

    [Fact]
    public void SayingSendItSendsAfterAShortPause()
    {
        Assert.Equal(DictationStep.None, DictationTiming.Next(0.5, true, voiceSend: true, false, 2, "fix it send it"));
        Assert.Equal(DictationStep.Send, DictationTiming.Next(1.0, true, voiceSend: true, false, 2, "fix it send it"));
        // Not with the option off, nor into a box that can't send.
        Assert.Equal(DictationStep.None, DictationTiming.Next(1.0, true, voiceSend: false, false, 2, "fix it send it"));
        Assert.Equal(DictationStep.None, DictationTiming.Next(1.0, false, voiceSend: true, false, 2, "fix it send it"));
    }

    [Fact]
    public void SendWhenIStopTalkingWaitsForThePause()
    {
        Assert.Equal(DictationStep.None, DictationTiming.Next(1.9, true, false, sendOnSilence: true, 2, "fix it"));
        Assert.Equal(DictationStep.Send, DictationTiming.Next(2.1, true, false, sendOnSilence: true, 2, "fix it"));
        Assert.Equal(DictationStep.None, DictationTiming.Next(2.1, true, false, sendOnSilence: true, 2, "")); // nothing heard yet
    }

    [Fact]
    public void NothingHeardForTwoMinutesStops()
    {
        Assert.Equal(DictationStep.None, DictationTiming.Next(119, true, false, false, 2, ""));
        Assert.Equal(DictationStep.Stop, DictationTiming.Next(121, true, false, false, 2, ""));
    }

    [Fact]
    public void FourFailuresInTenSecondsAreTooMany()
    {
        var failures = new DictationFailures();
        var start = DateTimeOffset.UnixEpoch;
        Assert.False(failures.Add(start));
        Assert.False(failures.Add(start.AddSeconds(3)));
        Assert.False(failures.Add(start.AddSeconds(6)));
        Assert.False(failures.Add(start.AddSeconds(11))); // the first has dropped out of the window
        Assert.True(failures.Add(start.AddSeconds(12)));
    }
}
