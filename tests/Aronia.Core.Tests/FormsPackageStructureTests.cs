using System.Reflection;
using Aronia.Forms;

namespace Aronia.Core.Tests;

/// <summary>The package's boundaries and its declaration as a content package.</summary>
public sealed class FormsPackageStructureTests
{
    [Fact]
    public void The_forms_package_never_references_razor_directly_or_through_another_package()
    {
        var start = typeof(FormEntry).Assembly;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var queue = new Queue<AssemblyName>();
        queue.Enqueue(start.GetName());
        var references = new List<string>();
        while (queue.Count > 0)
        {
            var name = queue.Dequeue();
            if (string.IsNullOrEmpty(name.Name) || !seen.Add(name.Name))
            {
                continue;
            }
            Assert.False(name.Name is "Aronia.Razor" or "Aronia.Forms.Razor", $"Aronia.Forms reaches {name.Name}.");
            Assembly assembly;
            try
            {
                assembly = Assembly.Load(name);
            }
            catch (FileNotFoundException)
            {
                continue;
            }
            foreach (var reference in assembly.GetReferencedAssemblies())
            {
                Assert.False(reference.Name is "Aronia.Razor" or "Aronia.Forms.Razor",
                    $"{assembly.GetName().Name} references {reference.Name}.");
                references.Add($"{assembly.GetName().Name} -> {reference.Name}");
                if (reference.Name?.StartsWith("Aronia", StringComparison.Ordinal) == true)
                {
                    queue.Enqueue(reference);
                }
            }
        }
        Assert.Contains("Aronia.Forms -> Aronia.Core", references);
        Assert.DoesNotContain(references, reference => reference.Contains("Razor", StringComparison.Ordinal));
    }

    [Fact]
    public void The_package_declares_its_prefix_and_its_forms_types()
    {
        var attribute = typeof(FormEntry).Assembly.GetCustomAttributes<ContentPackageAttribute>().Single();
        Assert.Equal("form", attribute.Prefix);
        Assert.Equal("form", FormEntry_Key());
        Assert.Equal("formShortTextInput", ShortTextInput_Key());
        Assert.Equal("formLongTextInput", LongTextInput_Key());
        Assert.Equal("formEmailInput", EmailInput_Key());
        Assert.Equal("formPhoneInput", PhoneInput_Key());
        Assert.Equal("formNumberInput", NumberInput_Key());
        Assert.Equal("formDateInput", DateInput_Key());
        Assert.Equal("formChoiceInput", ChoiceInput_Key());
        Assert.Equal("formMultipleChoiceInput", MultipleChoiceInput_Key());
        Assert.Equal("formCheckboxInput", CheckboxInput_Key());
        Assert.Equal("formRichTextInput", RichTextInput_Key());
        Assert.Equal("formOption", FormOption_Key());
    }

    private static string FormEntry_Key() => typeof(FormEntry).GetCustomAttributes<EntryAttribute>().Single().Key;
    private static string ShortTextInput_Key() => typeof(ShortTextInput).GetCustomAttributes<ComponentAttribute>().Single().Key;
    private static string LongTextInput_Key() => typeof(LongTextInput).GetCustomAttributes<ComponentAttribute>().Single().Key;
    private static string EmailInput_Key() => typeof(EmailInput).GetCustomAttributes<ComponentAttribute>().Single().Key;
    private static string PhoneInput_Key() => typeof(PhoneInput).GetCustomAttributes<ComponentAttribute>().Single().Key;
    private static string NumberInput_Key() => typeof(NumberInput).GetCustomAttributes<ComponentAttribute>().Single().Key;
    private static string DateInput_Key() => typeof(DateInput).GetCustomAttributes<ComponentAttribute>().Single().Key;
    private static string ChoiceInput_Key() => typeof(ChoiceInput).GetCustomAttributes<ComponentAttribute>().Single().Key;
    private static string MultipleChoiceInput_Key() => typeof(MultipleChoiceInput).GetCustomAttributes<ComponentAttribute>().Single().Key;
    private static string CheckboxInput_Key() => typeof(CheckboxInput).GetCustomAttributes<ComponentAttribute>().Single().Key;
    private static string RichTextInput_Key() => typeof(RichTextInput).GetCustomAttributes<ComponentAttribute>().Single().Key;
    private static string FormOption_Key() => typeof(FormOption).GetCustomAttributes<ComponentAttribute>().Single().Key;
}
