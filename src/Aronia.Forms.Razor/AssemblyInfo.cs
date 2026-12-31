using Aronia.Forms;
using Aronia.Razor;

// FormOption is only drawn inside a choice input's view; it is never a component on its own.
[assembly: WithoutView(typeof(FormOption))]
