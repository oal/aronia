// The form elements on a page rendered by Aronia.Forms.Razor (docs/spec/14-forms.md#forms): every
// form[data-aronia-form] posts as JSON to /__aronia/form and shows the answer in place, without loading the page
// again. The page works without this script; this only adds sending in place. It is @aronia-cms/forms's script, so
// every front end sends the same way.
import { enhanceForms } from "@aronia-cms/forms";

enhanceForms();
