import { createContext } from "react";

/** The locale of the page being rendered, for the words a component's view adds itself (a view gets only its own fields). */
export const PageLocale = createContext("en");
