module Factory.Core.Tests.UiLayoutTests

open Factory.Core
open Factory.Core.Tests.Support

let private planned = "src/loans/RenewDialog.tsx"

let tests : (string * (unit -> unit)) list =
    [ "popup layout: the planned file exists, it wins even if the popup is elsewhere too", fun () ->
          equal (planned, None) (UiLayout.decide planned false true [ "src/old/RenewDialog.tsx" ]) "planned"
          equal (planned, None) (UiLayout.decide planned true true [ "src/old/RenewDialog.tsx" ]) "planned, shared"
      "popup layout: found in exactly one other file and not shared keeps that file", fun () ->
          equal ("src/old/RenewDialog.tsx", None) (UiLayout.decide planned false false [ "src/old/RenewDialog.tsx" ]) "kept"
      "popup layout: found in exactly one other file and shared goes to the planned file and records the old one", fun () ->
          equal (planned, Some "src/old/RenewDialog.tsx") (UiLayout.decide planned true false [ "src/old/RenewDialog.tsx" ]) "moved"
      "popup layout: not found, or found in several files, goes to the planned file", fun () ->
          equal (planned, None) (UiLayout.decide planned false false []) "none"
          equal (planned, None) (UiLayout.decide planned true false []) "none, shared"
          equal (planned, None) (UiLayout.decide planned false false [ "a.tsx"; "b.tsx" ]) "several"
          equal (planned, None) (UiLayout.decide planned true false [ "a.tsx"; "b.tsx" ]) "several, shared"
      "popup layout: the same file listed twice counts once", fun () ->
          equal ("a.tsx", None) (UiLayout.decide planned false false [ "a.tsx"; "a.tsx" ]) "once" ]
