import assert from "node:assert/strict";
import { setTimeout as delay } from "node:timers/promises";
import type { HTTPRequest, Page } from "puppeteer";
import { clickButton } from "./browserActions";

export async function verifyInvestigationWorkspaceSwitch(
  page: Page,
  traceUrl: string,
  alternateWorkspace: { id: string; name: string },
) {
  const trace = new URL(traceUrl);
  const sourceWorkspace = trace.searchParams.get("workspace");
  assert.ok(sourceWorkspace);
  const panel = 'section[aria-label="Investigation"]';
  const isInvestigation = (request: HTTPRequest) =>
    request.method() === "POST" &&
    new URL(request.url()).pathname === "/api/tools/cognitive-context";

  await page.goto(traceUrl, { waitUntil: "domcontentloaded" });
  await page.locator('[data-testid="run-tool"]').click();
  await page.waitForSelector(panel);
  await clickButton(page, "Run investigation");
  await page.locator(`${panel} ::-p-text(Static call path)`).wait();

  const errors: string[] = [];
  const failed = new Set<HTTPRequest>();
  const intercept = (request: HTTPRequest) => {
    if (!isInvestigation(request))
      void request
        .continue()
        .catch((error: unknown) => errors.push(String(error)));
  };
  const recordFailure = (request: HTTPRequest) => {
    failed.add(request);
  };
  await page.setRequestInterception(true);
  page.on("request", intercept);
  page.on("requestfailed", recordFailure);
  try {
    const pending = page.waitForRequest(isInvestigation);
    await clickButton(page, "Run investigation");
    const request = await pending;
    assert.equal(request.headers()["x-sharpsense-workspace"], sourceWorkspace);

    await page
      .locator('::-p-aria(Selected workspace[role="combobox"])')
      .click();
    await page
      .locator(`::-p-aria(${alternateWorkspace.name}[role="option"])`)
      .click();
    await page.waitForFunction(
      (id) => new URL(location.href).searchParams.get("workspace") === id,
      {},
      alternateWorkspace.id,
    );
    await page.waitForSelector(panel, { hidden: true });

    const deadline = Date.now() + 5000;
    while (!failed.has(request) && Date.now() < deadline) await delay(25);
    assert.equal(
      request.failure()?.errorText,
      "net::ERR_ABORTED",
      "Switching workspace must abort the held investigation request.",
    );

    await page.evaluate(() => history.back());
    await page.waitForFunction(
      (workspace, nodeId) => {
        const url = new URL(location.href);
        return (
          url.pathname === "/tools" &&
          url.searchParams.get("workspace") === workspace &&
          url.searchParams.get("nodeId") === nodeId
        );
      },
      {},
      sourceWorkspace,
      trace.searchParams.get("nodeId"),
    );
    await page.locator('[data-testid="run-tool"]').click();
    await page.waitForSelector(panel);
    assert.match(
      await page.$eval(panel, (element) => element.textContent ?? ""),
      /Find which declarations and boundaries to inspect/,
      "Returning to the same trace must not restore the previous brief.",
    );
    assert.deepEqual(errors, []);
  } finally {
    page.off("request", intercept);
    page.off("requestfailed", recordFailure);
    await page.setRequestInterception(false);
  }
}
