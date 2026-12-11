using System.Text;
using Vision.Core;

namespace Vision.Windows;

// MARK: - A second look that hasn't been told what to expect
//
// A model checking its own work tends to see what it hoped for: "the dialog closed" after it clicked Close, whatever the
// picture shows. `screenshot` and `view_image` take a `question`, and it is answered by a separate look that is shown only
// that picture and the question — not the task, not what was tried, not what the answer should be. It quotes text exactly,
// says "not readable" rather than guessing, and gives the picture position of anything to click, which `mouse` takes as
// coordinates: "picture". Two tries, the second asking for a shorter answer; a look that fails says so and the picture is
// still shown. The same shape and words as Vision for macOS (PictureQuestion.swift).

public static class PictureQuestion
{
    public const string SystemPrompt =
        "You answer one question about one picture, from what is visible in it. You are not part of any task and have no " +
        "expectation of what the picture should show. Quote text exactly as it appears. If something is too small, blurred or " +
        "cut off to read, say \"not readable\" rather than guessing. If the question asks where something is, give its position " +
        "as the picture's pixel coordinates (x, y from the top-left corner) and say what you see there. Answer in a few lines, " +
        "plainly.";

    /// <summary>What a look is asked that failed the first time (the second is shorter).</summary>
    public const string RetryNote =
        "Answer in at most three short lines. Quote only what you can read clearly in the picture.";

    /// <summary>The answer for <paramref name="question"/> about <paramref name="image"/>, or a line saying the look failed.</summary>
    public static async Task<string> AskAsync(ILlmClient client, string model, PreparedImage image, string question,
                                              ThinkingLevel? thinking, CancellationToken cancellationToken)
    {
        for (var attempt = 1; attempt <= 2; attempt++)
        {
            var prompt = attempt == 1 ? question : question + "\n\n" + RetryNote;
            var messages = new List<LlmMessage>
            {
                new(MessageRole.User, prompt)
                {
                    Attachments = [new MessageAttachment(AttachmentKind.Image, image.Name, image.Data)],
                },
            };
            var request = new LlmRequest(SystemPrompt, messages, [], model, null, 600, thinking);
            var text = new StringBuilder();
            try
            {
                await foreach (var ev in client.StreamAsync(request, cancellationToken).ConfigureAwait(false))
                {
                    if (ev is LlmStreamEvent.Text delta) text.Append(delta.Delta);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception error)
            {
                return $"(The separate look at the picture failed: {error.Message} The picture is still shown above — read it yourself.)";
            }
            var answer = text.ToString().Trim();
            if (answer.Length > 0) return answer;
        }
        return "(The separate look had nothing to say about the picture. It is still shown above — read it yourself.)";
    }
}
