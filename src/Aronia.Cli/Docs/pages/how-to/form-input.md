# Add your own form input

Create a custom input for editor-built forms, with server-side validation and a Razor view.

> **At a glance**
>
> A custom input is a C# record implementing `IFormInput` paired with a Razor view inheriting `FormInputView<T>`.
>
> - [Validate answers](/docs/how-to/form-input#2-check-the-answer) in the record's `Check` method on the server for every submission.
> - Mark `Required` and `Name` with `[Invariant]`, or the host refuses to start.

Add a custom input type to editor-built forms. In this guide, you will add an order number input with regex validation by creating a model record, a server-side check, and a Razor view.

You need a Razor site [with forms configured](/docs/how-to/contact-form). For how forms work, see [Forms](/docs/topics/forms). To change how a built-in input renders instead, see [Change how a form looks](/docs/how-to/customize-forms).

## 1\. Write the input

Create a record in your model project that implements `IFormInput`:

```csharp
using System.Text.RegularExpressions;
using Aronia;
using Aronia.Forms;

[Component("orderNumberInput"), Display("Order number")]
public sealed partial record OrderNumberInput : IFormInput
{
    public required string Label { get; init; }

    public string? HelpText { get; init; }

    [Invariant]
    public bool Required { get; init; }

    [Invariant]
    public string? Name { get; init; }

    public string? Check(FormAnswer answer, FormCheckContext context)
    {
        if (answer.IsEmpty)
        {
            return null;
        }
        if (answer.Text is not { } text || !OrderNumber().IsMatch(text.Trim()))
        {
            return context.Locale == "nb"
                ? "Skriv ordrenummeret slik: A-12345."
                : "Write the order number like this: A-12345.";
        }
        return null;
    }

    [GeneratedRegex(@"^[A-Z]-\d{5}\z")]
    private static partial Regex OrderNumber();
}
```

Editors configure these properties on each input in the admin:

| Property | Purpose |
| --- | --- |
| `Label` | Text beside the input, translated per language |
| `HelpText` | Optional hint explaining what to enter |
| `Required` | Whether the visitor must fill in the field |
| `Name` | Optional key for CSV exports and custom code |

Mark `Required` and `Name` with `[Invariant]` so they stay identical across languages. The host refuses to start without `[Invariant]` on those properties.

You can add your own configuration properties, such as a prefix or limit. Mark any non-text properties with `[Invariant]` as well.

## 2\. Check the answer

`Check` runs on the server for every submission before anything is stored. Return an error message for the visitor, or `null` if the answer is valid.

- `answer.Text` holds a single submitted value. `answer.Values` holds all submitted values.
- `answer.IsEmpty` is `true` when the visitor left the field blank. The package rejects empty required fields before calling `Check`, except for checkboxes, so `IsEmpty` here usually means an optional field was skipped.
- `context.Locale` gives the visitor's language, and `context.Messages` provides the built-in localized messages.

> **Warning: The answer is text from a stranger**
>
> Anyone can post arbitrary payloads to the form endpoint regardless of your client-side markup. Validate everything you rely on in `Check`, and never log visitor answers.

## 3\. Draw the input

Create a Razor view in your host project that inherits from `FormInputView<T>`. The base class supplies the element IDs, submitted value, and accessibility attributes that link errors and help text to the control:

```razor
@using Aronia.Forms.Razor
@inherits FormInputView<OrderNumberInput>
<label for="@InputId">
    @Value.Label
    @if (Value.Required)
    {
        <span class="aronia-form-required" aria-hidden="true">@RequiredIndicator</span>
    }
</label>
@if (HelpId is not null)
{
    <p id="@HelpId" class="aronia-form-help">@Value.HelpText</p>
}
<input type="text" id="@InputId" name="@InputName" value="@Text"
       required="@Value.Required" @attributes="Aria" />
```

`FormView` renders the validation error below the input automatically.

| Member | Value |
| --- | --- |
| `Value` | The input configuration saved by the editor |
| `InputId`, `InputName` | The control's `id` and `name` attributes |
| `Text` | The visitor's submitted text when re-rendering with errors |
| `Values`, `Checked` | Submitted values for multi-value inputs and checkboxes |
| `Error` | The validation error message, or `null` |
| `HelpId` | The `id` for the help text element, or `null` if unset |
| `Aria` | The `aria-invalid` and `aria-describedby` attributes |

The host discovers the view by its model type, so no registration is needed.

## Check that it works

1. Start the host and open a form in the admin. **Order number** appears in the input picker.
2. Add it to the form and publish.
3. Submit `12345` on the site to confirm your validation message appears. Then submit `A-12345` and verify the submission arrives in the inbox.

## Leave out a built-in input

Exclude built-in input types you do not want using `Except`:

```csharp
[ContentModel(Include = typeof(IFormInput), Except = [typeof(PhoneInput)])]
public sealed partial class SiteModel : IContentModel;
```

Source: https://getaronia.com/docs/how-to/form-input
