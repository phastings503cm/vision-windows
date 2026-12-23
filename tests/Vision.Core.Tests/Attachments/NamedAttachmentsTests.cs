using System.Text;

namespace Vision.Core.Tests;

/// <summary>What a prompt's lines name goes with it again: every picture, and a kept document only Vision can read; what can't go
/// says why; and a prompt waits while they are read, then goes once — sent, or onto the task list.</summary>
public sealed class NamedAttachmentsTests : IDisposable
{
    private const string Images = @"C:\Users\pat\AppData\Roaming\Vision\attachments\c1\images\0123456789abcdef\";
    private const string Files = @"C:\Users\pat\AppData\Roaming\Vision\attachments\c1\files\0123456789abcdef\";

    private readonly TempDirectory _dir = new("vision-named");

    public void Dispose() => _dir.Dispose();

    // MARK: What goes along

    [Fact]
    public void PicturesAndKeptDocumentsGoAlongAndEverythingElseStaysALine()
    {
        var text = string.Join("\n",
            "Compare these",
            "",
            "Attached image: " + Images + "shot.png",
            @"Attached image: C:\Users\pat\Desktop\photo.jpg",
            "@" + Files + "report.pdf",
            "@\"" + Files + "Q3 plan.docx\"",
            "@" + Files + "stock.xlsx",
            "@" + Files + "deck.PPTX",
            // read_file reads these by their path.
            "@" + Files + "notes.md",
            "@" + Files + "server.log",
            // Vision can't read these either.
            "@" + Files + "old.doc",
            "@" + Files + "tools.zip",
            // Linked where they live: a file dropped with Alt held is named, not attached.
            @"@C:\Users\pat\Documents\report.pdf",
            @"@C:\files\report.pdf",
            @"@C:\src\files\");
        Assert.Equal(
            [
                LinkedPath.Image(Images + "shot.png"), LinkedPath.Image(@"C:\Users\pat\Desktop\photo.jpg"),
                new LinkedPath(Files + "report.pdf"), new LinkedPath(Files + "Q3 plan.docx"), new LinkedPath(Files + "stock.xlsx"), new LinkedPath(Files + "deck.PPTX"),
            ],
            NamedAttachments.In(text));
        Assert.Empty(NamedAttachments.In("How is it going?"));
        // A quoted line, or one inside a sentence, names nothing.
        Assert.Empty(NamedAttachments.In("> Attached image: " + Images + "shot.png\nsee @" + Files + "report.pdf please"));
    }

    // MARK: Reading a document

    [Fact]
    public void AKeptDocumentIsReadAsTheFileItWas()
    {
        var pdf = TestDocuments.Pdf(["Quarterly report"]);
        var store = AttachmentStore.ForChat("c1", _dir.Path);
        var path = store.KeptPath(store.SaveFile(new MessageAttachment(AttachmentKind.File, "report.pdf", pdf)))!;
        var link = Assert.Single(NamedAttachments.In("Again\n\n" + PromptPaths.Line(new LinkedPath(path))));

        var (document, problem) = NamedAttachments.ReadDocument(link.Path, withText: false);
        Assert.Null(problem);
        Assert.Equal(AttachmentKind.File, document!.Kind);
        Assert.Equal("report.pdf", document.Name);
        Assert.Equal(pdf, document.Data);
        Assert.Null(document.Digest); // read as the prompt is sent, like any attachment
        // Kept with another chat, it is the same copy again.
        Assert.Equal(PromptPaths.KeptFileHash(path), PromptPaths.KeptFileHash(AttachmentStore.ForChat("c2", _dir.Path).SaveFile(document).Insert(0, "/c2/")));

        // Into a running turn, where nothing else reads it, it goes with its text.
        var steered = NamedAttachments.ReadDocument(link.Path, withText: true).Attachment!;
        Assert.Contains("Quarterly report", steered.Digest!.Text, StringComparison.Ordinal);
        Assert.Contains("Quarterly report", AttachmentWire.FallbackText(steered), StringComparison.Ordinal);
    }

    [Fact]
    public void WhatCantGoSaysWhy()
    {
        var gone = Path.Combine(_dir.Path, "gone.pdf");
        Assert.Equal(NamedProblem.NotFound, NamedAttachments.ProblemAt(gone));
        Assert.Equal((null, NamedProblem.NotFound), NamedAttachments.ReadDocument(gone, withText: false));
        // A folder isn't a file.
        Assert.Equal(NamedProblem.NotFound, NamedAttachments.ProblemAt(_dir.Path));

        var huge = Path.Combine(_dir.Path, "huge.pdf");
        using (var file = File.Create(huge)) file.SetLength(NamedAttachments.MaxBytes + 1);
        Assert.Equal(NamedProblem.TooLarge, NamedAttachments.ProblemAt(huge));
        Assert.Equal((null, NamedProblem.TooLarge), NamedAttachments.ReadDocument(huge, withText: false));

        var fits = Path.Combine(_dir.Path, "fits.pdf");
        File.WriteAllBytes(fits, Encoding.ASCII.GetBytes("%PDF-1.7"));
        Assert.Null(NamedAttachments.ProblemAt(fits));

        Assert.Equal(NamedProblem.Unreadable, NamedAttachments.ProblemOf(new UnauthorizedAccessException()));
        Assert.Equal(NamedProblem.Unreadable, NamedAttachments.ProblemOf(new IOException("in use")));
        Assert.Equal(NamedProblem.NotFound, NamedAttachments.ProblemOf(new FileNotFoundException()));
        Assert.Equal(NamedProblem.NotFound, NamedAttachments.ProblemOf(new DirectoryNotFoundException()));
    }

    [Fact]
    public void TheChatSaysWhyEachLineWentAsText()
    {
        static NamedSkipped Picture(string path, NamedProblem problem) => new(LinkedPath.Image(path), problem);
        static NamedSkipped Document(string path, NamedProblem problem) => new(new LinkedPath(path), problem);

        Assert.Empty(NamedAttachments.SkippedNotes([]));
        Assert.Equal([@"Picture not found, so its line went as plain text: `C:\a.png`"],
            NamedAttachments.SkippedNotes([Picture(@"C:\a.png", NamedProblem.NotFound)]));
        Assert.Equal([@"Pictures not found, so their lines went as plain text: `C:\a.png`, `D:\b.png`"],
            NamedAttachments.SkippedNotes([Picture(@"C:\a.png", NamedProblem.NotFound), Picture(@"D:\b.png", NamedProblem.NotFound)]));
        // One line per reason, in the prompt's order.
        Assert.Equal(
            [
                @"Picture too large to attach (over 25 MB), so its line went as plain text: `C:\a.png`",
                @"Picture couldn't be read, so its line went as plain text: `C:\b.png`",
                @"File not found, so its line went as plain text: `C:\c.pdf`",
            ],
            NamedAttachments.SkippedNotes(
            [
                Picture(@"C:\a.png", NamedProblem.TooLarge), Picture(@"C:\b.png", NamedProblem.Unreadable), Document(@"C:\c.pdf", NamedProblem.NotFound),
            ]));
        Assert.Equal("Not found", NamedProblem.NotFound.Label());
        Assert.Equal("Too large to attach (over 25 MB)", NamedProblem.TooLarge.Label());
    }

    // MARK: Waiting for them, then going once

    /// <summary>A box as the composer has one: a prompt in a chat, sent (or put on the task list) through the hold, with each read
    /// finished by the test.</summary>
    private sealed class Box
    {
        public string Chat = "c1";
        public string Text = "Look\n\nAttached image: " + Images + "shot.png";
        public bool Running;
        public bool Refuses;
        public readonly List<string> Went = [];
        public readonly List<(TaskCompletionSource<string> Done, bool WithText)> Reads = [];
        public readonly List<bool> Shown = [];
        public readonly List<string> Left = [];
        public readonly NamedAttachmentHold<string> Hold;

        public Box() => Hold = new NamedAttachmentHold<string>((_, withText) =>
        {
            var done = new TaskCompletionSource<string>();
            Reads.Add((done, withText));
            return done.Task;
        }, () => (Chat, Text), _ => Running, () => Shown.Add(Hold!.Reading), (chat, _, forTaskList) => Left.Add(chat + (forTaskList ? " queued" : " sent")));

        public void Send() => Go("sent", Send, forTaskList: false);
        public void AddToTasks() => Go("queued", AddToTasks, forTaskList: true);

        /// <summary>Enter while a task-list run works: Send, which ends in "Add to tasks" within the same press.</summary>
        public void SendIntoATaskRun()
        {
            if (Hold.Holds(Chat, Text, forTaskList: false, SendIntoATaskRun)) return;
            AddToTasks();
        }

        private void Go(string how, Action again, bool forTaskList)
        {
            if (Hold.Holds(Chat, Text, forTaskList, again) || Text.Length == 0 || Refuses) return;
            Went.Add($"{how} {Hold.Ready ?? "with nothing"}");
            Text = "";
        }
    }

    [Fact]
    public void APromptOnItsWayToTheTaskListWaitsForItsPictureAndGoesOnce()
    {
        var box = new Box();
        box.AddToTasks();
        Assert.Empty(box.Went);
        Assert.True(box.Hold.Reading);
        // Pressed again, and Enter too, while the picture is still being read: nothing goes without it, and nothing goes twice.
        box.AddToTasks();
        box.Send();
        Assert.Empty(box.Went);
        Assert.Single(box.Reads).Done.SetResult("with shot.png");
        Assert.Equal(["queued with shot.png"], box.Went);
        Assert.False(box.Hold.Reading);
        Assert.Null(box.Hold.Ready);
        Assert.Equal([true, false], box.Shown);
        // The box is empty now.
        box.AddToTasks();
        Assert.Single(box.Went);
    }

    [Fact]
    public void EnterDuringATaskListRunPutsThePromptOnTheListWithItsPicture()
    {
        var box = new Box();
        box.SendIntoATaskRun();
        Assert.Single(box.Reads).Done.SetResult("with shot.png");
        // Read once, for Send, and still there for the list it ends on.
        Assert.Equal(["queued with shot.png"], box.Went);
        Assert.Single(box.Reads);
    }

    [Fact]
    public void APromptThatNamesNothingGoesAtOnce()
    {
        var box = new Box { Text = "Just words" };
        box.AddToTasks();
        Assert.Equal(["queued with nothing"], box.Went);
        Assert.Empty(box.Reads);
        Assert.Empty(box.Shown);
    }

    [Fact]
    public void AChangedPromptOrAnotherChatStaysInItsBox()
    {
        var changed = new Box();
        changed.Send();
        Assert.True(changed.Hold.ReadsFor(changed.Chat, changed.Text));
        changed.Text += "\nand one more thing";
        Assert.False(changed.Hold.ReadsFor(changed.Chat, changed.Text));
        Assert.Single(changed.Reads).Done.SetResult("with shot.png");
        Assert.Empty(changed.Went);
        Assert.False(changed.Hold.Reading);

        var left = new Box();
        left.Send();
        left.Chat = "c2";
        // The other chat's prompt doesn't wait for the first one's picture, and doesn't get it.
        left.Send();
        Assert.Equal(2, left.Reads.Count);
        left.Reads[0].Done.SetResult("with the first chat's");
        Assert.Empty(left.Went);
        Assert.True(left.Hold.Reading);
        left.Reads[1].Done.SetResult("with its own");
        Assert.Equal(["sent with its own"], left.Went);
        Assert.False(left.Hold.Reading);
        // The first chat hears that its prompt didn't go; a prompt changed on screen needs no word.
        Assert.Equal(["c1 sent"], left.Left);
        Assert.Empty(changed.Left);
        Assert.StartsWith("Not sent: you left this chat", NamedAttachments.LeftNote(forTaskList: false), StringComparison.Ordinal);
        Assert.StartsWith("Not added to this chat's tasks: you left", NamedAttachments.LeftNote(forTaskList: true), StringComparison.Ordinal);
    }

    [Fact]
    public void ADocumentsTextIsReadHereOnlyForTheRunningTurnNotForTheTaskList()
    {
        // The task list keeps only the bytes: a long scan read here would hold the prompt back for text that is thrown away.
        var queued = new Box { Running = true };
        queued.AddToTasks();
        Assert.False(Assert.Single(queued.Reads).WithText);
        queued.Reads[0].Done.SetResult("without its text");
        Assert.Equal(["queued without its text"], queued.Went);
        Assert.Single(queued.Reads);

        var steered = new Box { Running = true };
        steered.Send();
        Assert.True(Assert.Single(steered.Reads).WithText);
        steered.Reads[0].Done.SetResult("with its text");
        Assert.Equal(["sent with its text"], steered.Went);
    }

    [Fact]
    public void AChatLeftWhileItsPromptIsReadSaysSoUnlessItIsBackInTime()
    {
        var left = new Box();
        left.AddToTasks();
        left.Chat = "c2";
        left.Text = "";
        Assert.Single(left.Reads).Done.SetResult("with shot.png");
        Assert.Empty(left.Went);
        Assert.Equal(["c1 queued"], left.Left);

        // Back before it is read, a prompt sent in the other chat meanwhile: it goes after all, and only the other one stays behind.
        var back = new Box();
        var prompt = back.Text;
        back.Send();
        back.Chat = "c2";
        back.Text = prompt + " too";
        back.Send();
        back.Chat = "c1";
        back.Text = prompt;
        back.Reads[0].Done.SetResult("with shot.png");
        Assert.Equal(["sent with shot.png"], back.Went);
        Assert.Empty(back.Left);
        back.Reads[1].Done.SetResult("with the other's");
        Assert.Single(back.Went);
        Assert.Equal(["c2 sent"], back.Left);

        // Asked for again instead: once, with the later read.
        var again = new Box();
        again.Send();
        again.Chat = "c2";
        again.Send();
        again.Chat = "c1";
        again.Send();
        Assert.Equal(3, again.Reads.Count);
        again.Reads[0].Done.SetResult("read first");
        Assert.Empty(again.Went);
        again.Reads[2].Done.SetResult("read again");
        Assert.Equal(["sent read again"], again.Went);
        Assert.Empty(again.Left);
    }

    [Fact]
    public void ARefusedPromptIsReadAgainNextTime()
    {
        var box = new Box { Refuses = true };
        box.Send();
        box.Reads[0].Done.SetResult("as it was");
        Assert.Empty(box.Went);
        Assert.Null(box.Hold.Ready);
        box.Refuses = false;
        box.Send();
        Assert.Equal(2, box.Reads.Count);
        box.Reads[1].Done.SetResult("as it is");
        Assert.Equal(["sent as it is"], box.Went);
    }

    [Fact]
    public void ATurnThatStartsMeanwhileGetsTheDocumentsText()
    {
        var box = new Box();
        box.Send();
        Assert.False(box.Reads[0].WithText);
        box.Running = true;
        box.Reads[0].Done.SetResult("without its text");
        Assert.Empty(box.Went);
        Assert.True(box.Reads[1].WithText);
        box.Reads[1].Done.SetResult("with its text");
        Assert.Equal(["sent with its text"], box.Went);
    }

    [Fact]
    public void AReadThatFailsLeavesThePromptToSendAgain()
    {
        var box = new Box();
        box.Send();
        box.Reads[0].Done.SetException(new InvalidOperationException("broken"));
        Assert.Empty(box.Went);
        Assert.False(box.Hold.Reading);
        box.Send();
        box.Reads[1].Done.SetResult("with shot.png");
        Assert.Equal(["sent with shot.png"], box.Went);
    }
}
