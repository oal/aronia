// The photos the demonstration's hosts answer uploads.file with, from the starter blog's CC0 set
// (public/photos/CREDITS.md). The build copies them beside index.html, and each is fetched when a page first shows it,
// so they weigh nothing in the script. The addresses are relative to index.html: a site may serve it from any folder.
const photo = (name: string): string => `photos/${name}.jpg`;

export const photos = {
  chisel: photo("chisel"),
  clouds: photo("clouds"),
  garlic: photo("garlic"),
  lake: photo("lake"),
  loaf: photo("loaf"),
  tent: photo("tent"),
};
