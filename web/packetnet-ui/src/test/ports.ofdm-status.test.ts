// An ofdm-fm port's status card (plan-962 A5/A6): the rate each way beside a link, and the
// port's own ignored-settings and loss figures. A link the modem has not measured yet has no
// rate either way, and the card said "rate unknown out, rate unknown back" - the same fact
// twice. These pin the wording.
import { describe, it, expect } from "vitest";
import { linkRateText } from "@/screens/ports";

describe("an ofdm-fm link's rate line", () => {
  it("says rate unknown once when neither direction has been measured", () => {
    expect(linkRateText(null, null)).toBe("rate unknown");
  });

  it("names each direction as it is measured", () => {
    expect(linkRateText(29_000, 21_000)).toBe("29.0 kbit/s out, 21.0 kbit/s back");
    expect(linkRateText(250, 30_000)).toBe("250 bit/s out, 30.0 kbit/s back");
  });

  it("still says which direction is unknown when only one is", () => {
    expect(linkRateText(250, null)).toBe("250 bit/s out, rate unknown back");
    expect(linkRateText(null, 250)).toBe("rate unknown out, 250 bit/s back");
  });
});
