module Factory.Core.Tests.NpmFeedTests

open Factory.Core
open Factory.Core.Tests.Support

// Invented names only: acme, pkgs.example.test, made-up tokens.
let corp = "https://pkgs.example.test/acme/_packaging/feed/npm/registry/"
let registries = Some [ ("@acme", corp); ("", corp) ]
let scopedOnly = Some [ ("@acme", corp) ]

let lock (entries: (string * string) list) =
    let packages = entries |> List.map (fun (name, url) -> $"\"node_modules/{name}\": {{ \"version\": \"1.0.0\", \"resolved\": \"{url}\" }}") |> String.concat ","
    $"""{{ "lockfileVersion": 3, "packages": {{ "": {{ "name": "app" }}, {packages} }} }}"""

let legacy (name: string) (url: string) =
    $"""{{ "lockfileVersion": 1, "dependencies": {{ "{name}": {{ "version": "1.0.0", "resolved": "{url}" }} }} }}"""

let ok regs l = Result.isOk (PackageJsonChange.reviewWith regs "package-lock.json" None (Some l))
let refused regs l = Result.isError (PackageJsonChange.reviewWith regs "package-lock.json" None (Some l))

let tests: (string * (unit -> unit)) list =
    [ "npmrc: registry and scoped registry lines are read, comments are not", fun () ->
          let text = "; a comment\n# registry=https://no.example.test/\nregistry=https://a.example.test/npm/\n@acme:registry = https://b.example.test/\n//b.example.test/:_authToken=tok-0000\n"
          equal [ ("", "https://a.example.test/npm/"); ("@acme", "https://b.example.test/") ] (NpmRc.registries text) "registries"
      "npmrc: ${VAR} anywhere in a line is named, a commented one is not", fun () ->
          let text = "//b.example.test/:_authToken=${ACME_TOKEN}\n@acme:registry=https://${HOST}/\n# ${IGNORED}\n"
          equal [ "ACME_TOKEN"; "HOST" ] (NpmRc.variables text) "names"
      "npmrc: the secrets are the token, password and auth values, and their base64-decoded forms", fun () ->
          let b64 (s: string) = System.Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes s)
          let pw2, auth3 = b64 "pw-2222", b64 "yan:pw-3333"
          let text =
              "//a.example.test/:_authToken=tok-1111\n//b.example.test/:username=zed\n"
              + "//b.example.test/:_password=" + pw2 + "\n//c.example.test/:_auth=" + auth3 + "\nregistry=https://u:pw-4444@d.example.test/\n"
          let s = NpmRc.secrets text
          for expected in [ "tok-1111"; "pw-2222"; pw2; "yan:pw-3333"; "pw-3333"; auth3; "pw-4444"; b64 "zed:pw-2222" ] do
              check (List.contains expected s) $"{expected} is a secret"
          check (not (List.contains "zed" s)) "a user name alone is not"
      "npmrc: a value that is not a secret key is not a secret", fun () ->
          equal [] (NpmRc.secrets "registry=https://a.example.test/\nalways-auth=true\n") "none"
      "npm feed: a lockfile entry may come from a named registry, npmjs.org, or neither", fun () ->
          check (ok registries (lock [ "@acme/ui", corp + "@acme/ui/-/ui-1.0.0.tgz" ])) "scoped, from its registry"
          check (ok registries (lock [ "left-pad", "https://registry.npmjs.org/left-pad/-/left-pad-1.0.0.tgz" ])) "unscoped, npmjs"
          check (ok registries (lock [ "left-pad", corp + "left-pad/-/left-pad-1.0.0.tgz" ])) "unscoped, a named registry"
          check (ok scopedOnly (lock [ "@other/x", "https://registry.npmjs.org/@other/x/-/x-1.0.0.tgz" ])) "a scope with no registry resolves from npmjs"
          check (refused registries (lock [ "left-pad", "https://evil.example.test/left-pad-1.0.0.tgz" ])) "another host"
      "npm feed: a scope that has a registry resolves only from it (dependency confusion)", fun () ->
          check (refused registries (lock [ "@acme/ui", "https://registry.npmjs.org/@acme/ui/-/ui-1.0.0.tgz" ])) "scoped package from npmjs"
          let two = Some [ ("@acme", corp); ("@zed", "https://zed.example.test/npm/") ]
          check (refused two (lock [ "@acme/ui", "https://zed.example.test/npm/@acme/ui/-/ui-1.0.0.tgz" ])) "from another named registry"
          check (refused registries (legacy "@acme/ui" "https://registry.npmjs.org/@acme/ui/-/ui-1.0.0.tgz")) "version-1 lockfile too"
          check (ok registries (legacy "@acme/ui" (corp + "@acme/ui/-/ui-1.0.0.tgz"))) "version-1 from its registry"
          check (refused registries (lock [ "a/node_modules/@acme/ui", "https://registry.npmjs.org/@acme/ui/-/ui-1.0.0.tgz" ])) "nested install"
      "npm feed: scheme, host and path are compared, on a path segment boundary", fun () ->
          let bad url = refused registries (lock [ "@acme/ui", url ])
          check (bad "http://pkgs.example.test/acme/_packaging/feed/npm/registry/@acme/ui/-/ui-1.0.0.tgz") "http"
          check (bad "https://pkgs.example.test.evil.test/acme/_packaging/feed/npm/registry/@acme/ui/-/ui-1.0.0.tgz") "host suffix"
          check (bad "https://pkgs.example.test:8443/acme/_packaging/feed/npm/registry/@acme/ui/-/ui-1.0.0.tgz") "port"
          check (bad "https://pkgs.example.test/acme/_packaging/feed/npm/registry-evil/@acme/ui/-/ui-1.0.0.tgz") "prefix, not a segment"
          check (bad "https://pkgs.example.test/acme/_packaging/feed/npm/@acme/ui/-/ui-1.0.0.tgz") "shorter path"
          check (bad "https://pkgs.example.test/acme/_packaging/feed/npm/registry/../../x/-/ui-1.0.0.tgz") "dot segments"
          check (bad "https://pkgs.example.test/acme/_packaging/feed/npm/registry/%2e%2e/%2e%2e/x/-/ui-1.0.0.tgz") "encoded dot segments"
          check (bad "https://user:pw@pkgs.example.test/acme/_packaging/feed/npm/registry/@acme/ui/-/ui-1.0.0.tgz") "user info"
          check (ok registries (lock [ "@acme/ui", "HTTPS://PKGS.EXAMPLE.TEST:443/acme/_packaging/feed/npm/registry/@acme/ui/-/ui-1.0.0.tgz" ])) "case of scheme and host, default port"
      "npm feed: an http registry named in .npmrc relaxes nothing", fun () ->
          let plain = Some [ ("", "http://pkgs.example.test/npm/") ]
          check (refused plain (lock [ "x", "http://pkgs.example.test/npm/x/-/x-1.0.0.tgz" ])) "http registry"
      "npm feed: an entry the repo already had is trusted, and without a feed nothing is relaxed", fun () ->
          let l = lock [ "@acme/ui", "https://registry.npmjs.org/@acme/ui/-/ui-1.0.0.tgz" ]
          check (Result.isOk (PackageJsonChange.reviewWith registries "package-lock.json" (Some l) (Some l))) "unchanged"
          check (Result.isError (PackageJsonChange.review "package-lock.json" None (Some(lock [ "x", corp + "x/-/x-1.0.0.tgz" ])))) "no feed: a named registry is refused as before"
          check (Result.isError (PackageJsonChange.reviewWith None "package-lock.json" None (Some(lock [ "x", corp + "x/-/x-1.0.0.tgz" ])))) "None is review"
      "npm feed: .npmrc may stay as HEAD has it, never change, appear or (without a feed) exist", fun () ->
          let head = "@acme:registry=https://pkgs.example.test/npm/\n"
          check (Result.isOk (PackageJsonChange.reviewWith registries "web/.npmrc" (Some head) (Some head))) "unchanged"
          check (Result.isOk (PackageJsonChange.reviewWith registries "web/.npmrc" (Some head) (Some(head.Replace("\n", "\r\n"))))) "line endings only"
          check (Result.isError (PackageJsonChange.reviewWith registries "web/.npmrc" (Some head) (Some "@acme:registry=https://evil.example.test/\n"))) "edited"
          check (Result.isError (PackageJsonChange.reviewWith registries "web/.npmrc" (Some head) (Some(head + "registry=https://evil.example.test/\n")))) "line added"
          check (Result.isError (PackageJsonChange.reviewWith registries "web/.npmrc" None (Some head))) "added"
          check (Result.isError (PackageJsonChange.review "web/.npmrc" (Some head) (Some head))) "no feed: as today, any .npmrc stops the restore"
      "npm feed: an unchanged .npmrc without a feed is still refused, and says how to use it", fun () ->
          let head = "@acme:registry=https://pkgs.example.test/npm/\n"
          match PackageJsonChange.review "web/.npmrc" (Some head) (Some head) with
          | Error [ m ] -> check (m.Contains "FACTORY_NPMRC" && m.Contains "Private npm feed" && m.StartsWith "web/.npmrc:") "points to the setting"
          | _ -> check false "refused with one message"
          match PackageJsonChange.review "web/.npmrc" (Some head) (Some "registry=https://evil.example.test/\n") with
          | Error [ m ] -> check (m.Contains "cannot change") "an edit still says cannot change"
          | _ -> check false "refused"
    ]
