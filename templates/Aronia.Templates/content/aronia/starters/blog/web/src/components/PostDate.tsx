/** A date in the page's language. */
export function PostDate({ value, locale }: { value: string | null; locale: string }) {
  if (!value) return null; // a draft may not have one yet
  // In English the day comes first here; for 1 February to be February 1, use en-US.
  const format = new Intl.DateTimeFormat(locale === "en" ? "en-GB" : locale, { dateStyle: "long", timeZone: "UTC" });
  return <time dateTime={value}>{format.format(new Date(value))}</time>;
}
