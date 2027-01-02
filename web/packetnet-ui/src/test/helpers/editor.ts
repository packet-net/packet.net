import { fireEvent, screen, within } from "@testing-library/react";

/** Unfold one of the port editor's setup sections, which all start folded. */
export function unfold(section: "advanced" | "tait" | "netrom" | "map"): void {
  const toggle = within(screen.getByTestId(`section-${section}`)).getAllByRole("button")[0];
  if (toggle.getAttribute("aria-expanded") !== "true") fireEvent.click(toggle);
}
