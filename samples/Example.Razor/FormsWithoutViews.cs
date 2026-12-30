using Aronia.Forms;
using Aronia.Razor;

// The Razor sample does not render forms in this branch: the forms package's component views for Razor come in #830.
// Naming the components keeps the Razor build green until then; a view added later still takes its place.
[assembly: WithoutView(
    typeof(CheckboxInput),
    typeof(ChoiceInput),
    typeof(DateInput),
    typeof(EmailInput),
    typeof(FormOption),
    typeof(LongTextInput),
    typeof(MultipleChoiceInput),
    typeof(NumberInput),
    typeof(PhoneInput),
    typeof(RichTextInput),
    typeof(ShortTextInput))]
