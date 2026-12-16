import { describe, expect, it } from "vitest";
import { selectedCss, placementOf, readMessage, replyFor, transitionFor, type Spec } from "./mockup-logic";

const spec: Spec = {
  screen: "demo", template: "list-detail", data: {},
  slots: { header: [{ id: "export", component: "Button", locator: { role: "button", name: "Export" } }], "header.actions": [{ id: "x", component: "Button" }] },
  states: { ready: { initial: true }, empty: {} },
  transitions: [{ from: "ready", to: "empty", on: { click: { role: "button", name: "Export" } } }],
};
const parent = {};
const msg = (extra: object = {}, source: unknown = parent) => ({ source, data: { type: "designc-mockup", spec, state: "ready", mode: "use", ...extra } });

describe("readMessage", () => {
  it("accepts designc's message from the parent", () => expect(readMessage(msg(), parent)).toMatchObject({ state: "ready", mode: "use" }));
  it("ignores any other source (origin is opaque, so source is the check)", () => expect(readMessage(msg({}, {}), parent)).toBeNull());
  it("ignores other types and malformed specs", () => {
    expect(readMessage(msg({ type: "other" }), parent)).toBeNull();
    expect(readMessage(msg({ spec: null }), parent)).toBeNull();
    expect(readMessage(msg({ spec: { template: "t", slots: [] } }), parent)).toBeNull();
    expect(readMessage({ source: parent, data: "hi" }, parent)).toBeNull();
    expect(readMessage({ source: parent, data: null }, parent)).toBeNull();
  });
  it("defaults mode to use and state to null", () => expect(readMessage(msg({ mode: 7, state: 3 }), parent)).toMatchObject({ mode: "use", state: null }));
});

describe("selected", () => {
  it("reads ids, drops non-strings, defaults to none", () => {
    expect(readMessage(msg({ selected: ["a", 3, "b"] }), parent)!.selected).toEqual(["a", "b"]);
    expect(readMessage(msg(), parent)!.selected).toEqual([]);
    expect(readMessage(msg({ selected: "a" }), parent)!.selected).toEqual([]);
  });
  it("outline css names each id, nothing for none", () => {
    expect(selectedCss(["a", "b"], (x) => x)).toMatch(/^\[data-ui-id="a"\],\[data-ui-id="b"\]\{outline/);
    expect(selectedCss([], (x) => x)).toBe("");
  });
});

describe("replies", () => {
  it("select: the placement's slot, component, role and name", () =>
    expect(placementOf(spec, "export")).toEqual({ type: "mockup-select", id: "export", slot: "header", component: "Button", role: "button", name: "Export" }));
  it("select: subslot placement has null role and name", () => expect(placementOf(spec, "x")).toMatchObject({ slot: "header.actions", role: null, name: null }));
  it("unknown id gives nothing", () => expect(placementOf(spec, "nope")).toBeNull());
  it("use: a click the transition names changes state", () => expect(transitionFor(spec, "ready", "export")).toBe("empty"));
  it("use: no transition from another state, or for another placement", () => {
    expect(transitionFor(spec, "empty", "export")).toBeNull();
    expect(transitionFor(spec, "ready", "x")).toBeNull();
  });
  it("replyFor follows the mode", () => {
    const m = readMessage(msg(), parent)!;
    expect(replyFor(m, "export")).toEqual({ type: "mockup-state", to: "empty" });
    expect(replyFor({ ...m, mode: "select" }, "export")).toMatchObject({ type: "mockup-select", id: "export" });
    expect(replyFor(m, null)).toBeNull();
  });
});
