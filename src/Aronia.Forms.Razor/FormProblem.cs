namespace Aronia.Forms.Razor;

/// <summary>One problem of a form, in the form's order, with the input's label and ids.</summary>
public sealed class FormProblem
{
    internal FormProblem(string key, string label, string message, string inputId, string errorId)
    {
        Key = key;
        Label = label;
        Message = message;
        InputId = inputId;
        ErrorId = errorId;
    }

    /// <summary>The input's key.</summary>
    public string Key { get; }

    /// <summary>The input's label in the visitor's language.</summary>
    public string Label { get; }

    /// <summary>The problem's message in the visitor's language.</summary>
    public string Message { get; }

    /// <summary>The id of the input's first control.</summary>
    public string InputId { get; }

    /// <summary>The id of the input's error element.</summary>
    public string ErrorId { get; }
}
