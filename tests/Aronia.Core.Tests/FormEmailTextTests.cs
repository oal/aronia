using Aronia.Forms;
using Aronia.Storage;

namespace Aronia.Core.Tests;

/// <summary>The plain-text email to a form's recipients: stored labels, the link after the answers, and link-only.</summary>
public sealed class FormEmailTextTests
{
    private static FormSubmissionRow Row() => new(
        Guid.Parse("0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9e01"),
        "main", "en", Guid.Parse("0195f3b0-3000-7000-8000-000000000001"), "Contact us",
        [
            new("name", "Name", "name", ["Ada"], [], null),
            new("email", "Email", "email", ["ada@example.com"], [], null),
            new("message", "Message", "message", ["Hello there"], [], null),
        ],
        new DateTimeOffset(2027, 3, 1, 9, 0, 0, TimeSpan.Zero), new DateTimeOffset(2027, 3, 31, 9, 0, 0, TimeSpan.Zero),
        new DateTimeOffset(2027, 3, 31, 9, 0, 0, TimeSpan.Zero),
        false, null, null, "Thank you.", null);

    [Fact]
    public void The_email_holds_the_stored_labels_the_answers_and_the_link_after_them()
    {
        var message = FormSubmissionEmailJob.BuildMessage(Row(), "one@example.com", "ada@example.com", false,
            "https://cms.example.com/admin/forms/0195f3b0-3000-7000-8000-000000000001", FormMessages.English);
        Assert.Equal("New submission: Contact us", message.Subject);
        Assert.Equal(
            "Someone has sent the form \"Contact us\".\nSent: 2027-03-01 09:00 UTC\n\n"
            + "Name\n  Ada\n\nEmail\n  ada@example.com\n\nMessage\n  Hello there\n\n"
            + "Open it in the admin: https://cms.example.com/admin/forms/0195f3b0-3000-7000-8000-000000000001",
            message.Text);
        Assert.Equal("ada@example.com", message.ReplyTo);
        Assert.True(message.Private);
        Assert.Equal("en", message.Language);
    }

    [Fact]
    public void Link_only_has_no_answers_and_no_reply_to_and_uses_norwegian_when_the_submission_is_norwegian()
    {
        var row = Row() with { Locale = "nb", FormTitle = "Kontakt oss", Answers =
        [
            new("name", "Navn", "name", ["Ada"], [], null),
            new("message", "Melding", "message", ["Hei der"], [], null),
        ] };
        var message = FormSubmissionEmailJob.BuildMessage(row, "mottaker@example.com", "ada@example.com", true,
            "https://cms.example.com/admin/forms/0195f3b0-3000-7000-8000-000000000001", FormMessages.Norwegian);
        Assert.Equal("Ny innsending: Kontakt oss", message.Subject);
        Assert.Equal(
            "Noen har sendt inn skjemaet «Kontakt oss».\nSendt: 2027-03-01 09:00 UTC\n\n"
            + "Åpne den i administrasjonen: https://cms.example.com/admin/forms/0195f3b0-3000-7000-8000-000000000001",
            message.Text);
        Assert.Null(message.ReplyTo);
        Assert.DoesNotContain("Ada", message.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("Hei der", message.Text, StringComparison.Ordinal);
    }

    [Fact]
    public void A_form_title_with_a_line_break_cannot_break_the_subject_header()
    {
        var row = Row() with { FormTitle = "Contact\r\nus" };
        var message = FormSubmissionEmailJob.BuildMessage(row, "one@example.com", null, false, null, FormMessages.English);
        Assert.Equal("New submission: Contact  us", message.Subject);
        Assert.DoesNotContain("\r", message.Subject, StringComparison.Ordinal);
        Assert.DoesNotContain("\n", message.Subject, StringComparison.Ordinal);
        Assert.Contains("Name\n  Ada", message.Text, StringComparison.Ordinal);
    }

    [Fact]
    public void Header_cleaning_drops_direction_marks_and_other_format_characters()
    {
        var row = Row() with { FormTitle = "Title \u202Eabc\u200B\u200E\uFEFF x" };
        var message = FormSubmissionEmailJob.BuildMessage(row, "one@example.com", null, false, null, FormMessages.English);
        Assert.Equal("New submission: Title abc x", message.Subject);
        Assert.DoesNotContain("\u202E", message.Subject, StringComparison.Ordinal);
        Assert.DoesNotContain("\u200B", message.Subject, StringComparison.Ordinal);
        Assert.DoesNotContain("\u200E", message.Subject, StringComparison.Ordinal);
        Assert.DoesNotContain("\uFEFF", message.Subject, StringComparison.Ordinal);
    }

    [Fact]
    public void Address_hashes_are_keyed_by_the_submission()
    {
        var first = FormSubmissionEmailJob.HashAddress(Guid.Parse("0195f3b0-4000-7000-8000-000000000001"), "one@example.com");
        var second = FormSubmissionEmailJob.HashAddress(Guid.Parse("0195f3b0-4000-7000-8000-000000000002"), "one@example.com");
        Assert.NotEqual(first, second);
        Assert.Equal(first, FormSubmissionEmailJob.HashAddress(Guid.Parse("0195f3b0-4000-7000-8000-000000000001"), " ONE@example.com "));
        Assert.DoesNotContain("one@example.com", first, StringComparison.OrdinalIgnoreCase);
    }
}
