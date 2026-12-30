using System.Reflection;
using Aronia.Forms;
using Aronia.Hosting;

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
    public void The_answer_check_extension_point_is_one_method_on_the_input()
    {
        var check = typeof(IFormInput).GetMethod(nameof(IFormInput.Check))!;
        Assert.Equal([typeof(FormAnswer), typeof(FormCheckContext)], check.GetParameters().Select(p => p.ParameterType));
        Assert.Null(Type.GetType("Aronia.Forms.IFormInputCheck"));
        Assert.Null(Type.GetType("Aronia.Forms.FormInputChecks"));
        Assert.DoesNotContain(typeof(IFormInput).GetMethods(), method => method.Name == "CheckChoices");
        Assert.DoesNotContain(typeof(FormsBuilderExtensions).GetMethods(), method => method.Name == "AddFormInputCheck");
        Assert.NotNull(typeof(FormsBuilderExtensions).GetMethod(nameof(FormsBuilderExtensions.AddForms), [typeof(AroniaBuilder), typeof(Action<FormsOptions>)]));
    }

    [Fact]
    public void The_answer_types_and_internal_parts_keep_a_small_public_api()
    {
        Assert.False(typeof(FormMessagesRegistry).IsPublic);
        Assert.False(typeof(FormEntryValidator).IsPublic);

        var valuesConstructor = Assert.Single(typeof(FormAnswer).GetConstructors());
        Assert.Equal([typeof(IReadOnlyList<string>)], valuesConstructor.GetParameters().Select(p => p.ParameterType));
        Assert.Null(typeof(FormAnswer).GetConstructor(Type.EmptyTypes));
        Assert.NotNull(typeof(FormAnswer).GetMethod(nameof(FormAnswer.FromText), BindingFlags.Public | BindingFlags.Static));
        Assert.Null(typeof(FormAnswer).GetMethod("FromValues", BindingFlags.Public | BindingFlags.Static));
        Assert.DoesNotContain(typeof(FormAnswer).GetMethods(BindingFlags.Public | BindingFlags.Static), m => m.Name == "op_Implicit");
        Assert.Null(typeof(FormAnswer).GetMethod("<Clone>$", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic));
        Assert.NotNull(typeof(FormAnswer).GetProperty(nameof(FormAnswer.IsChecked)));

        Assert.Null(typeof(FormCheckContext).GetConstructor(Type.EmptyTypes));
        var contextConstructor = Assert.Single(typeof(FormCheckContext).GetConstructors());
        Assert.Equal([typeof(string), typeof(FormMessages)], contextConstructor.GetParameters().Select(p => p.ParameterType));
        Assert.Null(typeof(FormInputChecker).GetProperty("Messages", BindingFlags.Public | BindingFlags.Instance));
        Assert.Empty(typeof(FormInputChecker).GetConstructors());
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
