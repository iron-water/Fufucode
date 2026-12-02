import { describe, expect, it } from "bun:test";
import {
  buildPlaywrightLocatorFromDescriptor,
  buildStableCssSegment,
  detectDevSiteContext
} from "../src/shared/selectors";

describe("selectors & DevSite parsing", () => {
  it("builds stable CSS segments filtering hashed CSS-in-JS classes", () => {
    expect(
      buildStableCssSegment({
        tagName: "BUTTON",
        id: "save-btn",
        classes: ["css-1a2b3c", "btn-primary"]
      })
    ).toBe("#save-btn");

    expect(
      buildStableCssSegment({
        tagName: "INPUT",
        testId: "search-box",
        classes: ["sc-abc123", "field"]
      })
    ).toBe('[data-testid="search-box"]');

    expect(
      buildStableCssSegment({
        tagName: "DIV",
        classes: ["css-ab12ef", "panel-card"],
        nthOfType: 2
      })
    ).toBe("div.panel-card:nth-of-type(2)");
  });

  it("generates Playwright locators prioritized by testid -> role/name -> label", () => {
    expect(
      buildPlaywrightLocatorFromDescriptor({ tagName: "BUTTON", testId: "submit" }, "button")
    ).toBe('getByTestId("submit")');

    expect(
      buildPlaywrightLocatorFromDescriptor(
        { tagName: "BUTTON", role: "button", accessibleName: "Deploy" },
        "button"
      )
    ).toBe('getByRole("button", { name: "Deploy" })');
  });

  it("detects GitHub & GitLab PR/Issue/Actions contexts accurately", () => {
    const ghPr = detectDevSiteContext("https://github.com/fufucode/core/pull/42/files");
    expect(ghPr?.provider).toBe("github");
    expect(ghPr?.kind).toBe("pr");
    expect(ghPr?.number).toBe("42");

    const ghAct = detectDevSiteContext("https://github.com/fufucode/core/actions/runs/987654/job/112233");
    expect(ghAct?.kind).toBe("actions");
    expect(ghAct?.runId).toBe("987654");

    const glMr = detectDevSiteContext("https://gitlab.company.com/team/web/-/merge_requests/19");
    expect(glMr?.provider).toBe("gitlab");
    expect(glMr?.kind).toBe("mr");
    expect(glMr?.number).toBe("19");

    expect(detectDevSiteContext("https://example.com/docs")).toBeNull();
  });
});
