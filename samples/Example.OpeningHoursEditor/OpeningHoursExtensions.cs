using Aronia.AspNetCore;
using Aronia.Hosting;

namespace Example.OpeningHoursEditor;

public static class OpeningHoursExtensions
{
    /// <summary>
    /// Adds the editor <c>opening-hours/week</c> to the admin: a week's opening hours, a day per row. A field names it with
    /// <c>[Editor("opening-hours/week")]</c>. Its value is an object with <c>monday</c> to <c>sunday</c>, each with a time
    /// (<c>TimeOnly?</c>) in <c>opens</c> and <c>closes</c>, both null on a day that is closed.
    /// </summary>
    public static AroniaBuilder AddOpeningHours(this AroniaBuilder cms) =>
        cms.AddAdminExtension("opening-hours", extension => extension
            .Files(typeof(OpeningHoursExtensions).Assembly, "opening-hours")
            .Editor("week"));
}
