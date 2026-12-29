import { describe, expect, it } from "vitest";
import { acceptsMessage, renderedReply, selectedCss, placementOf, readMessage, replyFor, transitionFor, type Spec } from "./mockup-logic";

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

describe("revisioned preview", () => {
  it("accepts positive safe integer revisions and rejects malformed ones", () => {
    expect(readMessage(msg({ revision: 3 }), parent)?.revision).toBe(3);
    for (const revision of [0, -1, 1.5, Infinity, "3", null])
      expect(readMessage(msg({ revision }), parent)).toBeNull();
  });
  it("stamps both kinds of click with the rendered revision", () => {
    const m = readMessage(msg({ revision: 3 }), parent)!;
    expect(replyFor(m, "export")).toEqual({ type: "mockup-state", to: "empty", revision: 3 });
    expect(replyFor({ ...m, mode: "select" }, "export")).toMatchObject({ type: "mockup-select", revision: 3 });
    expect(renderedReply(m)).toEqual({ type: "mockup-rendered", revision: 3, state: "ready" });
    expect(renderedReply(readMessage(msg(), parent)!)).toBeNull();
  });
  it("does not regress a revision, including to a legacy message", () => {
    const m = readMessage(msg({ revision: 3 }), parent)!;
    expect(acceptsMessage(m, readMessage(msg({ revision: 2 }), parent)!)).toBe(false);
    expect(acceptsMessage(m, readMessage(msg(), parent)!)).toBe(false);
    expect(acceptsMessage(m, { ...m, mode: "select" })).toBe(true);
    expect(acceptsMessage(m, { ...m, revision: 4 })).toBe(true);
  });
});
