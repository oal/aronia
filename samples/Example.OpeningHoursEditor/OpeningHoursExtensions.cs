using Aronia.AspNetCore;
using Aronia.Hosting;

namespace Example.OpeningHoursEditor;

public static class OpeningHoursExtensions
{
    /// <summary>
    /// Adds the editor <c>opening-hours/week</c> to the admin: a week's opening hours, a day per row. A field names it with
    /// <c>[Editor("opening-hours/week")]</c>. Its value is an object with <c>monday</c> to <c>sunday</c>, each with a time
    /// (<c>TimeOnly?</c>) in <c>opens</c> and <c>closes</c>, both null on a day that is closed.
    /// It also adds a section at <c>/admin/opening-hours</c>.
    /// </summary>
    public static AroniaBuilder AddOpeningHours(this AroniaBuilder cms) =>
        cms.AddAdminExtension("opening-hours", extension => extension
            .Files(typeof(OpeningHoursExtensions).Assembly, "opening-hours")
            .Editor("week")
            // A section of its own at /admin/opening-hours, for everyone who can read entries.
            .Section(section => section
                .Title("en", "Opening hours")
                .Title("nb", "Åpningstider")
                .Title("da", "Åbningstider")
                .Title("sv", "Öppettider")
                .Title("de", "Öffnungszeiten")
                .Title("fr", "Horaires d'ouverture")
                .Icon("clock")
                .ShownFor("entries.find")));
}
