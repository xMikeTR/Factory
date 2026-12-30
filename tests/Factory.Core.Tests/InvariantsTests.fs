module Factory.Core.Tests.InvariantsTests

open Factory.Core
open Factory.Core.Tests.Support

let private examples = System.IO.Path.Combine(__SOURCE_DIRECTORY__, "..", "..", "examples", "fares-v3")
let private baseHandover =
    match Json.parseHandover (System.IO.File.ReadAllText(System.IO.Path.Combine(examples, "handover.json"))) with
    | Ok h -> h
    | Error es -> failwithf "%A" es

let private el id area =
    { Id = ElementId id; Name = id; CodeAreas = [ PathPattern.createOrFail area ]; Risk = Low; InScope = true; Repo = None; Why = None; Gaps = []; Kind = None }
let private inv id severity scope =
    { Id = id; Severity = severity; Why = $"Strings built into log lines cannot be searched by field ({id})."; Fix = "Pass a constant message and the values as fields."
      Scope = scope |> List.map ElementId; Rule = StructuredLogging }
let private handover invs = { baseHandover with Elements = [ el "S/Api" "src/Api/**"; el "S/Web" "web/**" ]; Invariants = invs }
let private lines file text = Invariants.scan StructuredLogging file text |> List.map fst

let tests: (string * (unit -> unit)) list =
    [ "invariants: C# flags interpolated and concatenated log calls and leaves message templates alone", fun () ->
          let src =
              String.concat "\n"
                  [ "logger.LogInformation($\"Shipped {id}\");"          // 1 interpolated
                    "_log.Info(\"Shipped \" + id);"                     // 2 literal + name
                    "_logger.LogError(ex, $\"Failed {id}\");"           // 3 exception first
                    "logger.LogWarning(\"Shipped {OrderId}\", id);"     // 4 template: fine
                    "logger.LogInformation($\"constant\");"             // 5 no hole: fine
                    "// logger.LogInformation($\"Shipped {id}\");"      // 6 comment
                    "var n = Math.Log(x) + \"a\";"                      // 7 not a logger
                    "catalog.Error(\"a\" + b);"                         // 8 not a logger
                    "log.Debug(string.Format(\"x {0}\", id));" ]        // 9 string.Format
          equal [ 1; 2; 3; 9 ] (lines "src/Api/Orders.cs" src) "only string-built calls"
      "invariants: F# flags sprintf and interpolation, not templates", fun () ->
          let src = String.concat "\n" [ "logger.LogInformation($\"Shipped {id}\")"; "log.Info (sprintf \"Shipped %s\" id)"; "logger.LogInformation(\"Shipped {OrderId}\", id)"; "_log.Info \"constant\"" ]
          equal [ 1; 2 ] (lines "src/Api/Orders.fs" src) "fs"
      "invariants: TS and JS flag template literals with a hole and concatenation, not constants or fields", fun () ->
          let src =
              String.concat "\n"
                  [ "console.log(`shipped ${id}`);"                      // 1
                    "logger.info('shipped ' + id);"                      // 2
                    "this.logger.error(msg + \" failed\");"              // 3
                    "console.log('shipped', id);"                        // 4 fields: fine
                    "console.log(`constant`);"                           // 5 no hole: fine
                    "logger.info(\"shipped\", { id });"                  // 6 fine
                    "const s = `a ${b}`;" ]                              // 7 not a log call
          equal [ 1; 2; 3 ] (lines "web/a.ts" src) "ts"
          equal [ 1 ] (lines "web/a.jsx" "console.warn(`x ${y}`)") "jsx is read too"
      "invariants: a trailing comment or a string literal that names a log call is not a call", fun () ->
          let src =
              String.concat "\n"
                  [ "Save(); // logger.LogInformation($\"Shipped {id}\");"           // 1 trailing comment
                    "var s = \"logger.Info(\\\"a\\\" + b)\";"                      // 2 inside a string
                    "var url = \"http://x\"; logger.Info(\"a\" + b);"                // 3 // inside a string, real call after it
                    "logger.Info(\"a\" + b); // fine here" ]                          // 4 real call, comment after
          equal [ 3; 4 ] (lines "src/Api/a.cs" src) "cs"
          equal [ 1 ] (lines "web/a.ts" "log.info('a' + b); // x\nlog.info('x'); // log.info('a' + b)" ) "ts"
          equal [ 2 ] (lines "src/a.fs" "log.Info \"x\" (* logger.Info(sprintf \"a %d\" b) *)\nlog.Info (sprintf \"a %d\" b) (* c *)") "fs block comment"
          equal [] (lines "src/a.fs" "log.Info \"x\" // logger.Info(sprintf \"a %d\" b)") "fs line comment"
      "invariants: block comments (one line or many, C# TS and F#) are not code", fun () ->
          let cs = String.concat "\n" [ "Save(); /* logger.LogInformation(\"Order \" + id); */"; "/* start"; "logger.LogInformation($\"Shipped {id}\");"; "end */ logger.Info(\"a\" + b);"; "logger.Info(\"c\" + d);" ]
          equal [ 4; 5 ] (lines "src/a.cs" cs) "cs: only code outside the comments"
          equal [ 4 ] (lines "web/a.ts" "/*\n log.info('a' + b);\n*/\nlog.info('c' + d);\n") "ts multi-line"
          equal [ 4 ] (lines "src/a.fs" "(* a\nlog.Info (sprintf \"a %d\" b)\n*)\nlog.Info (sprintf \"c %d\" d)") "fs multi-line"
      "invariants: a log call inside a multi-line string is not a call", fun () ->
          let cs = String.concat "\n" [ "var s = @\"line one"; "logger.Info(\"\"a\"\" + b);"; "end\"; logger.Info(\"c\" + d);" ]
          equal [ 3 ] (lines "src/a.cs" cs) "cs verbatim"
          equal [ 3 ] (lines "web/a.ts" "const s = `x\nlog.info('a' + b)\n`; log.info('c' + d);") "ts template literal"
      "invariants: verbatim, interpolated and template-literal constants joined with plus are string-built", fun () ->
          equal [ 1; 2; 3 ] (lines "src/a.cs" "logger.LogInformation(@\"Order \" + id);\nlogger.LogInformation($\"Order \" + id);\nlogger.LogInformation($@\"Order \" + id);") "cs"
          equal [ 1 ] (lines "web/a.ts" "console.log(`Order ` + id);") "ts"
          equal [] (lines "src/a.cs" "logger.LogInformation(@\"Order shipped\");\nlogger.LogInformation($\"Order shipped\");") "cs constants"
          equal [] (lines "web/a.ts" "console.log(`Order shipped`);") "ts constant"
      "invariants: an event id before the message does not hide a string-built call", fun () ->
          let src =
              String.concat "\n"
                  [ "logger.LogInformation(42, $\"Shipped {id}\");"
                    "logger.LogError(new EventId(7, \"x\"), ex, $\"Failed {id}\");"
                    "logger.LogError(42, ex, \"Failed \" + id);"
                    "logger.LogInformation(42, \"Shipped {OrderId}\", id);" ]
          equal [ 1; 2; 3 ] (lines "src/Api/a.cs" src) "event id first"
      "invariants: escaped braces are not interpolation holes", fun () ->
          equal [] (lines "src/Api/a.cs" "logger.LogInformation($\"Shipped {{Id}}\");") "doubled braces"
          equal [ 1 ] (lines "src/Api/a.cs" "logger.LogInformation($\"Shipped {{Id}} {id}\");") "a real hole after doubled braces"
          equal [] (lines "web/a.ts" "console.log(`shipped \\${id}`);") "escaped template substitution"
          equal [ 1 ] (lines "web/a.ts" "console.log(`shipped \\${id} ${id}`);") "a real one after"
      "invariants: a named constant template after the exception is not a string-built message", fun () ->
          equal [] (lines "src/Api/a.cs" "logger.LogError(ex, ErrorText, $\"customer {id}\");") "ex, template name, args"
          equal [] (lines "src/Api/a.cs" "logger.LogError(ErrorText, $\"customer {id}\");") "template name only"
          equal [ 1 ] (lines "src/Api/a.cs" "logger.LogError(LogLevel.Error, 42, ex, $\"customer {id}\");") "level, event id, exception, message"
          equal [ 1 ] (lines "src/Api/a.cs" "logger.LogError(caughtEx, $\"Failed {id}\");") "an Ex-suffixed exception name"
          equal [] (lines "src/Api/a.cs" "logger.LogError(err, $\"customer {id}\");") "err may be a template, not an exception"
          equal [] (lines "web/a.ts" "const ratio = count! / divisor; // console.log('x' + id);") "postfix ! then division: the comment stays a comment"
      "invariants: quotes inside interpolation holes and regex literals do not hide a later call", fun () ->
          equal [ 1 ] (lines "src/Api/a.cs" "var url = $\"{item ?? \"http://example\"}\"; logger.LogInformation(\"x \" + id);") "cs hole with nested quotes"
          equal [ 1 ] (lines "src/Api/a.cs" "logger.LogInformation($\"a {(x ? \"y\" : \"z\")} {id}\");") "a call whose message has nested quotes in a hole"
          equal [ 1 ] (lines "web/a.ts" "const s = `a ${b ?? \"c\"}`; console.log('x' + id);") "ts hole"
          equal [ 1 ] (lines "web/a.ts" "const quotes = /['\"]/; console.log(`id ${id}`);") "regex literal with quotes"
          equal [ 1 ] (lines "web/a.ts" "const r = /[/'\"]+/g; log.info('a' + b);") "slash inside a class"
          equal [] (lines "web/a.ts" "const r = /x/; // console.log(`id ${id}`)") "comment after a regex"
      "invariants: supports names the languages with a rule", fun () ->
          check (Invariants.supports "a.cs" && Invariants.supports "a.fsx" && Invariants.supports "a.TSX") "code"
          check (not (Invariants.supports "a.md" || Invariants.supports "a.csproj")) "other"
      "invariants: other languages and file types find nothing", fun () ->
          equal [] (lines "docs/a.md" "logger.Info($\"x {y}\")") "markdown"
          equal [] (lines "src/a.py" "logger.info(f'x {y}')") "python is not on the menu yet"
      "invariants: scope empty covers all code, scope names the elements whose files it covers", fun () ->
          let all = inv "INV-1" Hard []
          let web = inv "INV-2" Soft [ "S/Web" ]
          let h = handover [ all; web ]
          check (Invariants.applies h None all "anywhere/x.cs") "empty scope"
          check (Invariants.applies h None web "web/a.ts") "web file"
          check (not (Invariants.applies h None web "src/Api/a.cs")) "api file is not S/Web"
          check (not (Invariants.applies h None web "unowned/a.ts")) "unowned code is outside a named scope"
          let found = Invariants.findings h None [ "src/Api/a.cs", "log.Info(\"a\" + b);"; "web/a.ts", "console.log(`a ${b}`)" ]
          equal [ "INV-1", "src/Api/a.cs"; "INV-1", "web/a.ts"; "INV-2", "web/a.ts" ] (found |> List.map (fun f -> f.Invariant.Id, f.File)) "invariant, then file"
      "invariants: the ratchet counts per invariant, file and line text, so moving a line is not new", fun () ->
          let h = handover [ inv "INV-1" Hard [] ]
          let at text = Invariants.findings h None [ "src/Api/a.cs", text ]
          let old = "x();\nlog.Info(\"a\" + b);\n"
          let moved = "y();\nz();\nlog.Info(\"a\" + b);\n"
          equal 0 (Invariants.newSince (at old) (at moved)).Length "the same line, lower down: debt"
          equal 1 (Invariants.debt (at old) (at moved)).Length "debt"
          let twice = "log.Info(\"a\" + b);\nlog.Info(\"a\" + b);\n"
          equal 1 (Invariants.newSince (at old) (at twice)).Length "a second copy of the line is new"
          equal [ 2 ] (Invariants.newSince (at old) (at twice) |> List.map (fun f -> f.Line)) "the later copy"
          equal 1 (Invariants.newSince [] (at old)).Length "no baseline: all new"
      "invariants: hard and soft are told apart", fun () ->
          let h = handover [ inv "INV-1" Hard []; inv "INV-2" Soft [] ]
          let found = Invariants.findings h None [ "a.cs", "log.Info(\"a\" + b);" ]
          equal [ "INV-1" ] (Invariants.hard found |> List.map (fun f -> f.Invariant.Id)) "hard"
          equal [ "INV-2" ] (Invariants.soft found |> List.map (fun f -> f.Invariant.Id)) "soft"
      "invariants: explain prints the INV, where, why, fix and model reference", fun () ->
          let h = handover [ inv "INV-3" Hard [ "S/Web" ] ]
          let f = Invariants.findings h None [ "web/a.ts", "\n  console.log(`a ${b}`);" ] |> List.head
          equal
              ("[INV INV-3] web/a.ts:2 (hard) console.log(`a ${b}`);\n"
               + "Why: Strings built into log lines cannot be searched by field (INV-3).\n"
               + "Fix: Pass a constant message and the values as fields.\n"
               + "Model: invariants.json INV-3; rule structured-logging; scope elements S/Web")
              (Invariants.explain f) "template"
      "invariants: the handover JSON carries them and an old one has none", fun () ->
          let h = handover [ inv "INV-1" Hard []; inv "INV-2" Soft [ "S/Web" ] ]
          match Json.parseHandover (Json.writeHandover h) with
          | Ok back -> equal h.Invariants back.Invariants "round trip"
          | Error es -> failwithf "%A" es
          match Json.parseHandover (Json.writeHandover (handover [])) with
          | Ok back -> equal [] back.Invariants "none written, none read"
          | Error es -> failwithf "%A" es ]
