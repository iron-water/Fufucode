import { describe, expect, it } from "bun:test";
import {
  isSensitiveUrl,
  redactHeaders,
  redactText,
  redactUrl,
  requiresExtensionConfirmation
} from "../src/shared/redaction";

describe("redaction & sensitive domain guard", () => {
  it("strips auth, cookie, and secret headers while preserving benign headers", () => {
    const out = redactHeaders({
      Authorization: "Bearer super-secret-jwt",
      Cookie: "session=abc123",
      "Set-Cookie": "id=xyz; HttpOnly",
      "X-Api-Key": "my-api-key",
      "Content-Type": "application/json"
    });
    expect(out.Authorization).toBe("[REDACTED]");
    expect(out.Cookie).toBe("[REDACTED]");
    expect(out["Set-Cookie"]).toBe("[REDACTED]");
    expect(out["X-Api-Key"]).toBe("[REDACTED]");
    expect(out["Content-Type"]).toBe("application/json");
  });

  it("redacts URL query credentials and userinfo", () => {
    const out = redactUrl("https://alice:pw123@example.com/callback?code=9988&token=abc&page=2");
    expect(out).not.toContain("alice");
    expect(out).not.toContain("pw123");
    expect(out).not.toContain("9988");
    expect(out).not.toContain("abc");
    expect(out).toContain("page=2");
  });

  it("masks bearer and common provider tokens in logs", () => {
    const out = redactText("Authorization: Bearer eyJhbGciOi.123.456 key=ghp_1234567890abcdef123456");
    expect(out).toContain("Bearer [REDACTED]");
    expect(out).toContain("[REDACTED_TOKEN]");
    expect(out).not.toContain("eyJhbGciOi");
  });

  it("enforces extension-side confirmation on sensitive domains and risky actions", () => {
    expect(isSensitiveUrl("https://checkout.stripe.com/c/pay/123").sensitive).toBe(true);
    expect(isSensitiveUrl("https://internal.corp.local", ["*.corp.local"]).sensitive).toBe(true);
    expect(isSensitiveUrl("https://react.dev/learn").sensitive).toBe(false);

    expect(
      requiresExtensionConfirmation({
        action: "evaluate",
        url: "https://example.com"
      }).required
    ).toBe(true);

    expect(
      requiresExtensionConfirmation({
        action: "click",
        url: "https://example.com/cart",
        targetText: "立即付款 Submit Order"
      }).required
    ).toBe(true);

    expect(
      requiresExtensionConfirmation({
        action: "scroll",
        url: "https://react.dev/learn"
      }).required
    ).toBe(false);
  });
});
