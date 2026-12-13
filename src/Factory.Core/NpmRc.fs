namespace Factory.Core

open System
open System.Text
open System.Text.RegularExpressions

/// What the factory reads from an npmrc: the registries it names, the ${VAR} references that cannot expand in a container,
/// and the values that are a login. Pure text in, text out; the file itself is never stored or printed here.
[<RequireQualifiedAccess>]
module NpmRc =

    let private lines (text: string) =
        text.Split([| '\n'; '\r' |], StringSplitOptions.RemoveEmptyEntries)
        |> Array.map (fun l -> l.Trim())
        |> Array.filter (fun l -> l <> "" && not (l.StartsWith ";") && not (l.StartsWith "#") && not (l.StartsWith "["))

    let private unquote (v: string) =
        if v.Length >= 2 && ((v.StartsWith "\"" && v.EndsWith "\"") || (v.StartsWith "'" && v.EndsWith "'")) then v.Substring(1, v.Length - 2) else v

    /// key = value lines, comments and section headers dropped.
    let private entries (text: string) : (string * string) list =
        [ for l in lines text do
              match l.IndexOf '=' with
              | -1 -> ()
              | i -> yield l.Substring(0, i).Trim(), unquote (l.Substring(i + 1).Trim()) ]

    /// ("", url) for `registry=`, ("@scope", url) for `@scope:registry=`, in file order.
    let registries (text: string) : (string * string) list =
        entries text
        |> List.choose (fun (k, v) ->
            if k = "registry" then Some("", v)
            elif k.StartsWith "@" && k.EndsWith ":registry" then Some(k.Substring(0, k.Length - ":registry".Length), v)
            else None)

    /// The names of ${NAME} references, in order of appearance, once each.
    let variables (text: string) : string list =
        [ for l in lines text do
              for m in Regex.Matches(l, @"\$\{([^}?]*)\??\}") -> m.Groups.[1].Value ]
        |> List.distinct

    let private decode (s: string) =
        try Some(Encoding.UTF8.GetString(Convert.FromBase64String s)) with _ -> None

    let private encode (s: string) = Convert.ToBase64String(Encoding.UTF8.GetBytes s)

    /// Everything in the file that must never be printed or stored: the values of _authToken, _auth, _password and password
    /// keys, the base64-decoded forms of _auth and _password (and the user:password a basic header carries, with its
    /// base64), and a password written into a URL (user:password@host).
    let secrets (text: string) : string list =
        let es = entries text
        let tail (k: string) = (match k.LastIndexOf ':' with -1 -> k | i -> k.Substring(i + 1)).ToLowerInvariant()
        let head (k: string) = match k.LastIndexOf ':' with -1 -> "" | i -> k.Substring(0, i)
        let userOf (k: string) = es |> List.tryPick (fun (k2, v) -> if tail k2 = "username" && head k2 = head k then Some v else None)
        let fromKey =
            es
            |> List.collect (fun (k, v) ->
                match tail k with
                | "_authtoken" | "password" -> [ v ]
                | "_password" ->
                    let plain = decode v
                    [ yield v
                      match plain with
                      | Some p ->
                          yield p
                          match userOf k with
                          | Some u -> yield encode $"{u}:{p}"
                          | None -> ()
                      | None -> () ]
                | "_auth" ->
                    [ yield v
                      match decode v with
                      | Some up ->
                          yield up
                          match up.IndexOf ':' with
                          | -1 -> ()
                          | i -> yield up.Substring(i + 1)
                      | None -> () ]
                | _ -> [])
        let fromUrl =
            es
            |> List.collect (fun (_, v) ->
                [ for m in Regex.Matches(v, @"://[^/:@\s]*:([^/@\s]+)@") -> m.Groups.[1].Value ])
        (fromKey @ fromUrl) |> List.filter (fun s -> s <> "") |> List.distinct
