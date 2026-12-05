namespace FDull

open System
open System.IO
open System.Text
open System.Text.Json
open System.Text.Json.Nodes
open System.Xml.Linq
open FSharp.Compiler.CodeAnalysis
open FSharp.Compiler.Symbols
open FSharp.Compiler.Text
open FSharp.Compiler.Syntax
open FDull.Transport

type WorkspaceSource =
    { File: string
      Project: string
      Profile: string
      Digest: string }

type WorkspacePin = { File: string; Digest: string }

type WorkspaceExternal =
    { Path: string
      Kind: string
      Reason: string }

/// A project deliberately outside F# analysis; its build inputs remain protected.
type WorkspaceProjectExclusion = { File: string; Reason: string }

type WorkspaceScopeDocument =
    { Version: int
      External: WorkspaceExternal list
      ExcludedProjects: WorkspaceProjectExclusion list option }

/// One reviewed exception. Kind=warning grants the source line `#nowarn "<Identity>"` in File, for a
/// warning the compiler preset does not require; its Owner is `<file>`.
type WorkspaceCapability =
    { File: string
      Owner: string
      Kind: string
      Identity: string
      Reason: string }

type WorkspaceProject =
    { File: string
      Profile: string
      References: string list }

/// A dependency on an exact project owned by another policy. All paths except
/// Project are relative to the repository root declared by Repository.Root.
/// An F# target (.fsproj) names its Profile and omits Kind. A C#/VB target
/// (.csproj/.vbproj) sets Kind to "implementation", omits Profile, and must be
/// pinned in the target policy's Inputs inside its reviewed implementation scope.
/// PolicyDigest is the target policy's normalized digest (`fdull policy-digest`).
type WorkspaceRepositoryReference =
    { Project: string
      Target: string
      Policy: string
      PolicyDigest: string
      Profile: string option
      Kind: string option }

type WorkspaceRepository =
    { Root: string
      SharedInputs: WorkspacePin list
      References: WorkspaceRepositoryReference list }

type WorkspaceAssemblyPin = { Identity: string; Digest: string }

/// One reviewed data vocabulary entry for a consuming project, independent of declaration count.
type WorkspaceDataContract =
    { Project: string
      Identity: string
      Assemblies: WorkspaceAssemblyPin list
      Reason: string }

type WorkspacePolicyDocument =
    { Version: int
      Repository: WorkspaceRepository option
      Projects: WorkspaceProject list
      Sources: WorkspaceSource list
      Inputs: WorkspacePin list
      External: WorkspaceExternal list option
      ExcludedProjects: WorkspaceProjectExclusion list option
      DataContracts: WorkspaceDataContract list option
      Capabilities: WorkspaceCapability list
      Domains: string list
      Constructors: string list }

type WorkspaceUse =
    { File: string
      Owner: string
      Kind: string
      Identity: string }

/// Advisory evidence for an actual unsatisfied finding, not a permission entry.
type WorkspaceReviewFinding =
    { Diagnostic: SafetyDiagnostic
      Owner: string
      Kind: string
      Identity: string
      Resolution: string }

/// Validate the exported invocation as well as the MSBuild property defaults.
module WorkspaceCompilerPolicy =
    let required =
        [ "--langversion:10.0"
          "--noframework"
          "--warn:5"
          "--warnon:21,22,52,1178,1182,3180,3218,3391,3395,3559,3570,3579,3582,3878"
          "--checked+"
          "--checknulls+"
          "--deterministic+"
          "--targetprofile:netcore"
          "--nocopyfsharpcore" ]

    let validate (arguments: string list) =
        let known =
            required
            @ [ "-g"
                "--debug:portable"
                "--optimize+"
                // Only withholds other assemblies' inlining data from the optimizer; checking and warnings are unchanged.
                "--crossoptimize-"
                "--target:library"
                "--target:exe"
                "--warnaserror"
                "--warnaserror+"
                "--warnaserror:3239"
                "--warnaserror-:3180"
                "--fullpaths"
                "--flaterrors"
                "--highentropyva+"
                "--simpleresolution"
                "--define:TRACE"
                "--define:RELEASE"
                "--define:NULLABLE"
                "--define:NET"
                "--define:NET10_0"
                "--define:NETCOREAPP"
                "--define:NET5_0_OR_GREATER"
                "--define:NET6_0_OR_GREATER"
                "--define:NET7_0_OR_GREATER"
                "--define:NET8_0_OR_GREATER"
                "--define:NET9_0_OR_GREATER"
                "--define:NET10_0_OR_GREATER"
                "--define:NETCOREAPP1_0_OR_GREATER"
                "--define:NETCOREAPP1_1_OR_GREATER"
                "--define:NETCOREAPP2_0_OR_GREATER"
                "--define:NETCOREAPP2_1_OR_GREATER"
                "--define:NETCOREAPP2_2_OR_GREATER"
                "--define:NETCOREAPP3_0_OR_GREATER"
                "--define:NETCOREAPP3_1_OR_GREATER" ]
            |> Set.ofList

        let approved argument =
            Set.contains argument known
            || [ "-o:"; "-r:"; "--doc:"; "--embed:"; "--pathmap:"; "--sourcelink:" ]
               |> List.exists (fun prefix ->
                   argument.StartsWith(prefix, StringComparison.Ordinal)
                   && argument.Length > prefix.Length)

        if
            required |> List.exists (fun flag -> not (List.contains flag arguments))
            || not (
                List.contains "--warnaserror" arguments
                || List.contains "--warnaserror+" arguments
            )
        then
            Error "BUILD002: The exported compiler invocation omits a required safety setting."
        elif
            (arguments |> List.filter ((=) "--warnaserror-:3180") |> List.length) > 1
            || (arguments |> List.exists (fun argument -> not (approved argument)))
        then
            Error "BUILD002: The exported compiler invocation contains an unsupported or disabling flag."
        else
            Ok()

    /// The symbols rules_dotnet defines for a net11.0 target beside the ones a net10.0 target shares
    /// with it. A net11.0 target defines these and not `NET10_0`.
    let private net11Symbols = [ "--define:NET11_0"; "--define:NET11_0_OR_GREATER" ]

    /// The settings a policy of `version` accepts. Version three describes a Bazel workspace:
    /// rules_dotnet always passes these console, manifest and output settings, and none of them changes
    /// what the compiler checks. Its targets build for net10.0 or net11.0, and one target defines the
    /// symbols of exactly one of them. Every other version keeps exactly the MSBuild settings of
    /// `validate`.
    let validateFor (version: int) (arguments: string list) =
        if version <> 3 then
            validate arguments
        elif
            List.contains "--define:NET10_0" arguments
            && net11Symbols |> List.exists (fun symbol -> List.contains symbol arguments)
        then
            Error "BUILD002: The exported compiler invocation defines the symbols of more than one target framework."
        else
            arguments
            |> List.filter (fun argument ->
                not (
                    List.contains
                        argument
                        ([ "--utf8output"; "--nowin32manifest"; "--nologo"; "--debug-" ] @ net11Symbols)
                )
                && not (
                    [ "--pdb:"; "--refout:" ]
                    |> List.exists (fun prefix ->
                        argument.StartsWith(prefix, StringComparison.Ordinal)
                        && argument.Length > prefix.Length)
                ))
            |> validate

    // FCS emits this optimize warning after ParseAndCheckProject, during task lowering.
    // An external inline helper can produce the same unknown range and text, so this
    // shape alone does not establish origin. Each included project's authored source
    // diagnostics must also pass, and external API calls require exact review.
    let compatibleTaskAwaiterWarning number subcategory file startLine startColumn endLine endColumn message =
        number = 3180
        && subcategory = "optimize"
        && file = "unknown"
        && startLine = 1
        && startColumn = 0
        && endLine = 1
        && endColumn = 0
        && message = "The mutable local 'awaiter' is implicitly allocated as a reference cell because it has been captured by a closure. This warning is for informational purposes only to indicate where implicit allocations are performed."

/// The pin a consumer records for a dependency policy: SHA-256 over the exact policy
/// bytes after every Repository.References[].PolicyDigest string token, quotes
/// included, is replaced by the two bytes `""`. All other bytes are hashed as read.
/// The bytes must be strict UTF-8 JSON with no duplicate or escaped property names.
module WorkspacePolicyDigest =
    type private Place =
        | Root
        | Repository
        | References
        | Reference
        | Pin
        | Other

    let private ambiguous () =
        invalidOp "BUILD005: Policy JSON is invalid or ambiguous for a policy digest."

    let rec private skip (text: string) index =
        if index < text.Length && List.contains text[index] [ ' '; '\t'; '\n'; '\r' ] then
            skip text (index + 1)
        else
            index

    /// The index after the closing quote of a string token whose content starts at index.
    let rec private stringEnd (text: string) index =
        if index >= text.Length then ambiguous ()
        elif text[index] = '\\' then stringEnd text (index + 2)
        elif text[index] = '"' then index + 1
        else stringEnd text (index + 1)

    let rec private scalarEnd (text: string) index =
        if
            index < text.Length
            && not (List.contains text[index] [ ','; ']'; '}'; ' '; '\t'; '\n'; '\r' ])
        then
            scalarEnd text (index + 1)
        else
            index

    let private child place key =
        match place with
        | Root -> if key = "Repository" then Repository else Other
        | Repository -> if key = "References" then References else Other
        | Reference -> if key = "PolicyDigest" then Pin else Other
        | References
        | Pin
        | Other -> Other

    /// Returns the index after one value and the pin spans found so far, latest first.
    let rec private value (text: string) place index (spans: (int * int) list) =
        let index = skip text index

        if index >= text.Length then
            ambiguous ()
        elif text[index] = '"' then
            let finish = stringEnd text (index + 1)
            finish, (if place = Pin then (index, finish) :: spans else spans)
        elif place = Pin then
            ambiguous ()
        elif text[index] = '{' then
            members text place Set.empty (index + 1) true spans
        elif text[index] = '[' then
            elements text place (index + 1) true spans
        else
            scalarEnd text index, spans

    and private members (text: string) place (seen: Set<string>) index first spans =
        let index = skip text index

        if first && index < text.Length && text[index] = '}' then
            index + 1, spans
        elif index < text.Length && text[index] = '"' then
            let finish = stringEnd text (index + 1)
            let key = text.Substring(index + 1, finish - index - 2)

            if key.Contains '\\' || Set.contains key seen then
                ambiguous ()

            let colon = skip text finish

            if colon >= text.Length || text[colon] <> ':' then
                ambiguous ()

            let after, spans = value text (child place key) (colon + 1) spans
            let next = skip text after

            if next < text.Length && text[next] = ',' then
                members text place (Set.add key seen) (next + 1) false spans
            elif next < text.Length && text[next] = '}' then
                next + 1, spans
            else
                ambiguous ()
        else
            ambiguous ()

    and private elements (text: string) place index first spans =
        let index = skip text index

        if first && index < text.Length && text[index] = ']' then
            index + 1, spans
        else
            let after, spans =
                value text (if place = References then Reference else Other) index spans

            let next = skip text after

            if next < text.Length && text[next] = ',' then
                elements text place (next + 1) false spans
            elif next < text.Length && text[next] = ']' then
                next + 1, spans
            else
                ambiguous ()

    /// The parsed text without a byte-order mark, and the canonical bytes the digest hashes.
    let private normalize (bytes: byte array) =
        if bytes.LongLength > 64L * 1024L * 1024L then
            invalidOp "BUILD003: A workspace policy exceeds the supported 64 MiB size."

        let strict = UTF8Encoding(false, true)
        let text = strict.GetString bytes
        let start = if text.StartsWith('\uFEFF') then 1 else 0

        JsonNode.Parse(
            text.Substring start,
            JsonNodeOptions(),
            JsonDocumentOptions(AllowDuplicateProperties = false, MaxDepth = 64)
        )
        |> ignore

        let finish, spans = value text Root start []

        if skip text finish <> text.Length then
            ambiguous ()

        text.Substring start,
        spans
        |> List.fold
            (fun (current: string) (first, last) -> current.Substring(0, first) + "\"\"" + current.Substring last)
            text
        |> strict.GetBytes

    /// The canonical bytes hashed by the policy digest.
    let canonical bytes = normalize bytes |> snd

    let ofBytes bytes = canonical bytes |> SafetyPolicy.digest

    /// One read of a policy file: the text that is decoded and the digest of the same bytes.
    let internal snapshot path =
        if FileInfo(path).Length > 64L * 1024L * 1024L then
            invalidOp "BUILD003: A workspace policy exceeds the supported 64 MiB size."

        let text, canonical = File.ReadAllBytes path |> normalize
        text, SafetyPolicy.digest canonical

    let file path = snapshot path |> snd

module internal WorkspacePolicy =
    let profiles =
        set
            [ "PURE"
              "PURE_HELPER"
              "CONTRACTS"
              "BOUNDARY"
              "ADAPTER"
              "TEST"
              "GUARD_TOOLING" ]

    let externalKinds = [ "implementation"; "automation"; "tooling" ]

    let ruleReviewable profile (rule: string) =
        SafetyRules.knownDiagnostic rule
        && not (rule.StartsWith("BUILD", StringComparison.Ordinal))
        && not (rule.StartsWith("ATTR", StringComparison.Ordinal))
        && not (rule.StartsWith("FS", StringComparison.Ordinal))
        && not (List.contains rule [ "DATA001"; "DATA005"; "MODEL001"; "MODEL002"; "MODEL003"; "EFFECT001" ])
        && (not (List.contains profile [ "PURE"; "PURE_HELPER"; "CONTRACTS" ])
            || (profile = "PURE_HELPER" && rule = "STYLE003"))

    let captureIdentity rule (sourcePath: string list, payloadPath: string list) =
        rule + " | " + Codec.encode [ sourcePath; payloadPath ]

    let validCaptureIdentity (identity: string) =
        let parts = identity.Split([| " | " |], 2, StringSplitOptions.None)

        if parts.Length <> 2 then
            false
        else
            try
                let paths = Codec.decode<string list list> parts[1]

                let rec validPayload =
                    function
                    | [] -> true
                    | "field" :: name :: rest -> not (String.IsNullOrWhiteSpace name) && validPayload rest
                    | "tuple" :: index :: rest ->
                        not (String.IsNullOrWhiteSpace index)
                        && index |> Seq.forall (fun c -> c >= '0' && c <= '9')
                        && (index = "0" || not (index.StartsWith("0", StringComparison.Ordinal)))
                        && validPayload rest
                    | _ -> false

                match paths with
                | [ path; payload ] ->
                    List.contains parts[0] [ "EFFECT003"; "NULL005"; "MUT010" ]
                    && path.Length >= 3
                    && List.contains path[1] [ "binding"; "parameter"; "property" ]
                    && (path[1] <> "property" || path.Length = 3)
                    && path |> List.forall (String.IsNullOrWhiteSpace >> not)
                    && validPayload payload
                    && captureIdentity parts[0] (path, payload) = identity
                | _ -> false
            with _ ->
                false

    let reviewResolution profile (rule: string) kind =
        if kind = "warning" then
            "contract-review"
        elif
            rule.StartsWith("BUILD", StringComparison.Ordinal)
            || rule.StartsWith("ARCH", StringComparison.Ordinal)
        then
            "analysis-blocked"
        else
            let reviewable =
                match kind with
                | "type"
                | "attribute"
                | "constructor" -> true
                | "member" ->
                    not (List.contains profile [ "PURE"; "PURE_HELPER" ])
                    || rule = "EFFECT001"
                    || (profile = "PURE_HELPER" && rule = "STYLE003")
                | "rule"
                | "capture" -> ruleReviewable profile rule
                | _ -> false

            if reviewable then "contract-review" else "code-change"

    let reviewGuidance profile rule kind =
        let scope =
            "using this item's exact File, Owner and Identity, with a Reason supported by source review"

        let contract =
            match kind with
            | "constructor" ->
                "Review the exact identity in Constructors and the helper's invariant checks. Constructor approval does not approve its effect calls."
            | "type" ->
                "Review a Capabilities entry with Kind=type, "
                + scope
                + ". Type approval does not approve the type's methods. Nested payload requirements remain checked."
            | "attribute" ->
                "Review a Capabilities entry with Kind=attribute, "
                + scope
                + ". The identity includes the resolved attribute, target and arguments. Separate API and interop checks remain enforced."
            | "capture" ->
                "Review a Capabilities entry with Kind=capture, "
                + scope
                + ". Its identity uses the authored binding, constructor parameter or auto property and payload path; a generated field name or ordinary rule key cannot replace it. Callback bodies and effect calls remain checked."
            | "rule" ->
                "Review a Capabilities entry with Kind=rule, "
                + scope
                + ". This is an exception for the displayed rule and symbol/path; it does not approve unrelated APIs or findings."
            | "warning" ->
                "Review a Capabilities entry with Kind=warning, "
                + scope
                + ". It grants this #nowarn directive in this file alone; every other directive, warning and rule stays checked."
            | _ ->
                "Review a Capabilities entry with Kind=member, "
                + scope
                + ". A type approval or profile assignment does not approve this API; nested types and other findings remain checked."

        let explanation =
            match reviewResolution profile rule kind with
            | "analysis-blocked" ->
                "Resolve the protected-input, project or analysis blocker and rerun review. BUILD/ARCH blockers cannot be resolved by a capability entry; the inventory is partial."
            | "code-change" when rule.StartsWith("FS", StringComparison.Ordinal) ->
                "Fix the compiler diagnostic and rerun review; warnings are errors. Compiler diagnostics have no permission entry."
            | "code-change" when kind = "data" ->
                "Change the DTO to a supported immutable representation and review its definition and assembly pins. Type/member/rule permissions cannot bypass structural DataContracts validation."
            | "code-change" when rule = "STYLE003" && profile = "PURE" ->
                "PURE prohibits raw accumulation; a member or rule permission in PURE cannot override it. Use an approved combinator, or keep the caller PURE and isolate the implementation in a named helper. Manually review that helper's declaration-scoped profile entry (Kind=profile, Identity=PURE_HELPER) and its exact member permission. PURE_HELPER alone does not approve the API."
            | "code-change" when kind = "member" ->
                profile
                + " prohibits this ruled API even if an exact member permission exists. Change the implementation to satisfy the rule. For ambient effects, pass required data into pure code and keep the effect implementation in a reviewed adapter."
            | "code-change" ->
                profile
                + " does not allow an exemption for this finding. Change the source as the diagnostic requires; adding a type or member permission does not suppress a source/path requirement."
            | _ ->
                let eligibility =
                    if rule = "STYLE003" && profile = "PURE_HELPER" then
                        "PURE_HELPER makes raw accumulation eligible for exact review; the profile alone does not approve the API. "
                    elif rule = "STYLE003" then
                        profile + " allows exact review of this accumulation API. "
                    elif rule = "EFFECT001" then
                        "This resolved API is outside the approved catalog; "
                        + profile
                        + " allows explicit API contract review. "
                    elif kind = "warning" then
                        "The compiler preset does not require this warning, so a policy can grant its suppression in this file. "
                    else
                        profile + " allows exact " + kind + " contract review for this finding. "

                eligibility
                + contract
                + " Change the source instead if the contract cannot be justified."

        rule + ": " + explanation

    let internal localFile (file: string) =
        not (String.IsNullOrWhiteSpace file)
        && not (Path.IsPathRooted file)
        && not (file.Contains('\\'))
        && file.Split('/')
           |> Array.forall (fun part -> part <> "" && part <> "." && part <> "..")

    /// A Bazel target of the package that holds the policy, spelled `:name`. The name starts with an
    /// ASCII letter or digit and continues with letters, digits, `.`, `_`, `+` or `-`.
    let internal target (name: string) =
        match List.ofSeq name with
        | ':' :: first :: rest ->
            Char.IsAsciiLetterOrDigit first
            && rest
               |> List.forall (fun character ->
                   Char.IsAsciiLetterOrDigit character
                   || List.contains character [ '.'; '_'; '+'; '-' ])
        | _ -> false

    /// A source that several Bazel workspaces share lives outside each of them: one to sixteen `../`
    /// segments, then an ordinary local path.
    let internal sharedFile (file: string) =
        let rec local count (text: string) =
            if count < 16 && text.StartsWith("../", StringComparison.Ordinal) then
                local (count + 1) (text.Substring 3)
            else
                count > 0 && localFile text

        local 0 file

    /// Versions one and two keep every source inside the workspace. Version three also takes a shared one.
    let private validSource (version: int) (file: string) =
        localFile file || (version = 3 && sharedFile file)

    /// A shared source is named by its shortest path from the workspace root. One file then has one
    /// name, and no `../` spelling can alias a file inside the workspace.
    let private shortestPath (root: string) (file: string) =
        Path.GetRelativePath(root, Path.GetFullPath(file, root)).Replace('\\', '/') = file

    /// Version three names Bazel targets. Versions one and two name F# project files.
    let private validProject (version: int) (project: WorkspaceProject) =
        Set.contains project.Profile profiles
        && (if version = 3 then
                target project.File && List.forall target project.References
            else
                localFile project.File
                && Path.GetExtension project.File = ".fsproj"
                && List.forall localFile project.References)

    let internal digest (value: string) =
        not (String.IsNullOrEmpty value)
        && value.Length = 71
        && value.StartsWith("sha256:", StringComparison.Ordinal)
        && value.Substring(7)
           |> Seq.forall (fun character ->
               (character >= '0' && character <= '9') || (character >= 'a' && character <= 'f'))

    /// An implementation edge targets a reviewed C# or VB project of another policy.
    let internal implementationEdge (edge: WorkspaceRepositoryReference) =
        List.contains (Path.GetExtension edge.Target) [ ".csproj"; ".vbproj" ]

    let private validEdgeShape (edge: WorkspaceRepositoryReference) =
        match Path.GetExtension edge.Target, edge.Profile, edge.Kind with
        | ".fsproj", Some profile, None -> Set.contains profile profiles
        | ".csproj", None, Some "implementation"
        | ".vbproj", None, Some "implementation" -> true
        | _ -> false

    let private validRepositoryRoot value =
        let rec segments count (text: string) =
            if text = ".." then
                true
            elif count < 16 && text.StartsWith("../", StringComparison.Ordinal) then
                segments (count + 1) (text.Substring 3)
            else
                false

        not (String.IsNullOrWhiteSpace value) && segments 1 value

    let repositoryRoot root (document: WorkspacePolicyDocument) =
        match document.Repository with
        | None -> Path.GetFullPath root
        | Some repository -> Path.GetFullPath(repository.Root, root)

    let private inside root path =
        let relative = Path.GetRelativePath(root, path).Replace('\\', '/')

        relative <> ".."
        && not (relative.StartsWith("../", StringComparison.Ordinal))
        && not (Path.IsPathRooted relative)

    let private realInside root path =
        let root = Path.GetFullPath root
        let path = Path.GetFullPath path

        if not (inside root path) then
            false
        else
            let rec check (seen: Set<string>) current =
                if Set.contains current seen || seen.Count >= 128 then
                    false
                elif current = root then
                    true
                else
                    let seen = Set.add current seen

                    let linked =
                        (Directory.Exists current || File.Exists current)
                        && File.GetAttributes(current) &&& FileAttributes.ReparsePoint = FileAttributes.ReparsePoint

                    let target =
                        if not linked then
                            None
                        elif Directory.Exists current then
                            DirectoryInfo(current).ResolveLinkTarget(true)
                            |> External.required "repository.real-directory"
                            |> _.FullName
                            |> Some
                        else
                            FileInfo(current).ResolveLinkTarget(true)
                            |> External.required "repository.real-file"
                            |> _.FullName
                            |> Some

                    (target |> Option.forall (fun path -> inside root path && check seen path))
                    && check seen (Path.GetDirectoryName current |> External.required "repository.parent")

            check Set.empty path

    let internal validateRepositoryStructure root (document: WorkspacePolicyDocument) =
        match document.Version, document.Repository with
        | 1, None
        | 3, None -> ()
        | 2, Some repository ->
            if not (validRepositoryRoot repository.Root) then
                invalidOp "BUILD005: Repository.Root must name a bounded ancestor."

            let repoRoot = repositoryRoot root document

            if not (realInside repoRoot (Path.GetFullPath root)) then
                invalidOp "BUILD005: Invalid repository root."

            let shared = repository.SharedInputs |> List.map _.File

            if shared.Length <> (Set.ofList shared).Count then
                invalidOp "BUILD005: Duplicate shared input."

            repository.SharedInputs
            |> List.iter (fun pin ->
                let full = Path.Combine(repoRoot, pin.File)

                if
                    not (localFile pin.File)
                    || not (digest pin.Digest)
                    || not (realInside repoRoot full)
                    || inside (Path.GetFullPath root) full
                then
                    invalidOp "BUILD005: Invalid repository shared-input pin.")

            let projects = document.Projects |> List.map _.File |> Set.ofList

            let edges =
                repository.References |> List.map (fun edge -> edge.Project, edge.Target)

            if edges.Length <> (Set.ofList edges).Count then
                invalidOp "BUILD005: Duplicate cross-policy project reference."

            // Constructor approvals stay bound to the policy that declares them. Domain
            // visibility is policy-wide and would change a consumer's classification.
            if not repository.References.IsEmpty && not document.Domains.IsEmpty then
                invalidOp "BUILD005: Cross-policy domain visibility is unsupported."

            repository.References
            |> List.iter (fun edge ->
                let target = Path.Combine(repoRoot, edge.Target)
                let policy = Path.Combine(repoRoot, edge.Policy)

                if
                    not (Set.contains edge.Project projects)
                    || not (localFile edge.Target)
                    || not (localFile edge.Policy)
                    || Path.GetFileName edge.Policy <> "fdull.json"
                    || not (validEdgeShape edge)
                    || not (digest edge.PolicyDigest)
                    || inside (Path.GetFullPath root) target
                    || inside (Path.GetFullPath root) policy
                    || not (
                        inside (Path.GetDirectoryName policy |> External.required "repository.policy-parent") target
                    )
                    || not (realInside repoRoot target)
                    || not (realInside repoRoot policy)
                then
                    invalidOp "BUILD005: Invalid cross-policy project reference.")
        | _ -> invalidOp "BUILD005: Missing or unsupported workspace policy version."

    let crossReferences root (document: WorkspacePolicyDocument) project =
        match document.Repository with
        | None -> []
        | Some repository ->
            let repoRoot = repositoryRoot root document

            repository.References
            |> List.filter (fun edge -> edge.Project = project)
            |> List.map (fun edge ->
                edge, Path.GetRelativePath(root, Path.Combine(repoRoot, edge.Target)).Replace('\\', '/'))

    let buildInputPaths root (document: WorkspacePolicyDocument) =
        let local =
            document.Inputs
            |> List.map (fun pin -> Path.Combine(root, pin.File), pin.Digest)

        let shared =
            match document.Repository with
            | None -> []
            | Some repository ->
                let repoRoot = repositoryRoot root document

                repository.SharedInputs
                |> List.map (fun pin -> Path.Combine(repoRoot, pin.File), pin.Digest)

        local @ shared

    /// The MSBuild commands read project files, which a Bazel workspace does not have. Every one of them
    /// fails a version-three policy with this message.
    let internal requireProjects (document: WorkspacePolicyDocument) =
        if document.Version = 3 then
            invalidOp
                "BUILD003: A version-three policy describes a Bazel workspace; check it with lint or review and --manifest."

    /// MSBuildAllProjects is advisory: a custom Import need not append itself to that
    /// property. Review every authored pinned project/control file's literal imports.
    let internal validatePinnedImports root (document: WorkspacePolicyDocument) =
        match document.Repository with
        | None -> ()
        | Some _ ->
            let repoRoot = repositoryRoot root document
            let pins = buildInputPaths root document |> List.map fst |> Set.ofList

            pins
            |> Set.iter (fun file ->
                if
                    List.contains
                        (Path.GetExtension file
                         |> Option.ofObj
                         |> Option.defaultValue ""
                         |> _.ToLowerInvariant())
                        [ ".fsproj"; ".csproj"; ".vbproj"; ".props"; ".targets" ]
                then
                    let directory =
                        Path.GetDirectoryName file |> External.required "repository.import-parent"

                    let xml = XDocument.Load file

                    xml.Descendants()
                    |> Seq.filter (fun item -> item.Name.LocalName = "Import")
                    |> Seq.iter (fun item ->
                        if item.Attribute(XName.Get "Sdk") |> Option.ofObj |> Option.isSome then
                            invalidOp "BUILD005: Authored SDK or missing-path import is unsupported."

                        let literal =
                            item.Attribute(XName.Get "Project")
                            |> External.required "BUILD005: Authored import has no Project path."
                            |> _.Value

                        if
                            String.IsNullOrWhiteSpace literal
                            || literal <> literal.Trim()
                            || Path.IsPathRooted literal
                            || [ '$'; '@'; '%'; '*'; '?'; ';'; '|' ] |> List.exists literal.Contains
                        then
                            invalidOp "BUILD005: Authored dynamic or ambiguous import is unsupported."

                        let normalized = literal.Replace('\\', Path.DirectorySeparatorChar)
                        let target = Path.GetFullPath(normalized, directory)

                        if
                            not (realInside repoRoot target)
                            || not (Set.contains target pins)
                            || not (File.Exists target)
                        then
                            invalidOp ("BUILD005: Authored repository import is unpinned: " + literal)))

    let externalEntries (document: WorkspacePolicyDocument) =
        match document.External with
        | Some entries -> entries
        | None -> []

    let dataContracts (document: WorkspacePolicyDocument) =
        document.DataContracts |> Option.defaultValue []

    let excludedProjects (document: WorkspacePolicyDocument) =
        document.ExcludedProjects |> Option.defaultValue []

    /// C#/VB projects pinned in Inputs inside a reviewed implementation External entry.
    let implementationProjects (document: WorkspacePolicyDocument) =
        let implementations =
            externalEntries document
            |> List.filter (fun entry -> entry.Kind = "implementation")

        document.Inputs
        |> List.map _.File
        |> List.filter (fun file ->
            List.contains (Path.GetExtension file) [ ".csproj"; ".vbproj" ]
            && implementations
               |> List.exists (fun entry ->
                   file = entry.Path || file.StartsWith(entry.Path + "/", StringComparison.Ordinal)))
        |> Set.ofList

    let decodeScope (text: string) =
        let json = JsonNode.Parse text |> External.required "workspace.scope"
        let fields = json.AsObject()

        if not (fields.ContainsKey "External") then
            fields.Add("External", JsonArray())

        if not (fields.ContainsKey "ExcludedProjects") then
            fields.Add("ExcludedProjects", JsonArray())

        fields.ToJsonString() |> Codec.decode<WorkspaceScopeDocument>

    let private decodeDocument (text: string) =
        let json = JsonNode.Parse text |> External.required "workspace.policy"
        let fields = json.AsObject()

        if not (fields.ContainsKey "External") then
            fields.Add("External", JsonArray())

        if not (fields.ContainsKey "DataContracts") then
            fields.Add("DataContracts", JsonArray())

        if not (fields.ContainsKey "ExcludedProjects") then
            fields.Add("ExcludedProjects", JsonArray())

        if not (fields.ContainsKey "Repository") then
            fields.Add("Repository", JsonNode.Parse("null"))

        // An F# edge omits Kind; an implementation edge omits Profile.
        fields["Repository"]
        |> Option.ofObj
        |> Option.filter (fun node -> node.GetValueKind() = JsonValueKind.Object)
        |> Option.bind (fun node -> node.AsObject()["References"] |> Option.ofObj)
        |> Option.filter (fun node -> node.GetValueKind() = JsonValueKind.Array)
        |> Option.iter (fun node ->
            node.AsArray()
            |> Seq.choose Option.ofObj
            |> Seq.filter (fun item -> item.GetValueKind() = JsonValueKind.Object)
            |> Seq.iter (fun item ->
                let reference = item.AsObject()

                [ "Profile"; "Kind" ]
                |> List.iter (fun name ->
                    if not (reference.ContainsKey name) then
                        reference.Add(name, JsonNode.Parse("null")))))

        fields.ToJsonString() |> Codec.decode<WorkspacePolicyDocument>

    /// Parse historical policy metadata without touching the current checkout.
    let decodeStructure text =
        let document = decodeDocument text

        if document.Sources.IsEmpty || document.Projects.IsEmpty then
            invalidOp "BUILD005: Missing workspace project or source assignments."

        match document.Version, document.Repository with
        | 1, None -> ()
        | 3, None ->
            if not (excludedProjects document).IsEmpty then
                invalidOp "BUILD005: A version-three policy cannot exclude projects."
        | 3, Some _ -> invalidOp "BUILD005: A version-three policy cannot declare a Repository."
        | 2, Some repository ->
            if not (validRepositoryRoot repository.Root) then
                invalidOp "BUILD005: Repository.Root must name a bounded ancestor."

            if
                repository.SharedInputs.Length
                <> (repository.SharedInputs |> List.map _.File |> Set.ofList).Count
            then
                invalidOp "BUILD005: Duplicate shared input."

            let projects = document.Projects |> List.map _.File |> Set.ofList

            let edges =
                repository.References |> List.map (fun edge -> edge.Project, edge.Target)

            if edges.Length <> (Set.ofList edges).Count then
                invalidOp "BUILD005: Duplicate cross-policy project reference."

            repository.SharedInputs
            |> List.iter (fun pin ->
                if not (localFile pin.File) || not (digest pin.Digest) then
                    invalidOp "BUILD005: Invalid shared-input pin.")

            repository.References
            |> List.iter (fun edge ->
                if
                    not (Set.contains edge.Project projects)
                    || not (localFile edge.Target)
                    || not (localFile edge.Policy)
                    || Path.GetFileName edge.Policy <> "fdull.json"
                    || not (validEdgeShape edge)
                    || not (digest edge.PolicyDigest)
                then
                    invalidOp "BUILD005: Invalid cross-policy reference.")
        | _ -> invalidOp "BUILD005: Missing or unsupported workspace policy version."

        document.Projects
        |> List.iter (fun project ->
            if not (validProject document.Version project) then
                invalidOp "BUILD005: Invalid workspace project assignment.")

        let sources = document.Sources |> List.map _.File

        let assignments =
            document.Sources |> List.map (fun source -> source.File, source.Project)

        let inputs = document.Inputs |> List.map _.File

        if
            assignments.Length <> (Set.ofList assignments).Count
            || inputs.IsEmpty
            || inputs.Length <> (Set.ofList inputs).Count
        then
            invalidOp "BUILD005: Duplicate source or missing/duplicate build input."

        if
            document.Sources
            |> List.groupBy _.File
            |> List.exists (fun (_, assignments) ->
                assignments
                |> List.map (fun source -> source.Profile, source.Digest)
                |> Set.ofList
                |> Set.count
                <> 1)
        then
            invalidOp "BUILD005: Shared source assignments must have the same profile and digest."

        document.Sources
        |> List.iter (fun source ->
            if
                not (validSource document.Version source.File)
                || not (localFile source.Project)
                || not (Set.contains source.Profile profiles)
                || not (digest source.Digest)
            then
                invalidOp "BUILD005: Invalid workspace source assignment.")

        document.Inputs
        |> List.iter (fun pin ->
            if not (localFile pin.File) || not (digest pin.Digest) then
                invalidOp "BUILD005: Invalid workspace build input.")

        let projects = document.Projects |> List.map _.File |> Set.ofList
        let inputFiles = Set.ofList inputs

        if document.Version = 2 then
            document.Projects
            |> List.iter (fun project ->
                let directory =
                    Path.GetDirectoryName project.File |> Option.ofObj |> Option.defaultValue ""

                let lock = Path.Combine(directory, "packages.lock.json").Replace('\\', '/')

                if
                    not (Set.contains project.File inputFiles)
                    || not (Set.contains lock inputFiles)
                    || not (
                        document.Sources
                        |> List.exists (fun source ->
                            source.Project = project.File && source.Profile = project.Profile)
                    )
                then
                    invalidOp "BUILD005: Project, lock, or source assignment is missing from the policy.")

        document.Sources
        |> List.iter (fun source ->
            if
                not (Set.contains source.Project projects)
                || (document.Version = 2
                    && not (
                        document.Projects
                        |> List.exists (fun project ->
                            project.File = source.Project && project.Profile = source.Profile)
                    ))
            then
                invalidOp "BUILD005: Source belongs to an unknown project.")

        [ document.Domains; document.Constructors ]
        |> List.iter (fun identities ->
            if
                identities.Length <> (Set.ofList identities).Count
                || identities |> List.exists String.IsNullOrWhiteSpace
            then
                invalidOp "BUILD005: Empty or duplicate domain/constructor identity.")

        let capabilities =
            document.Capabilities
            |> List.map (fun entry -> entry.File, entry.Owner, entry.Kind, entry.Identity)

        if capabilities.Length <> (Set.ofList capabilities).Count then
            invalidOp "BUILD005: Duplicate workspace capability."

        document.Capabilities
        |> List.iter (fun entry ->
            if
                not (Set.contains entry.File (Set.ofList sources))
                || String.IsNullOrWhiteSpace entry.Owner
                || String.IsNullOrWhiteSpace entry.Identity
                || String.IsNullOrWhiteSpace entry.Reason
                || not (
                    List.contains entry.Kind [ "member"; "type"; "rule"; "capture"; "profile"; "attribute"; "warning" ]
                )
            then
                invalidOp "BUILD005: Invalid workspace capability.")

        dataContracts document
        |> List.iter (fun entry ->
            if
                not (Set.contains entry.Project projects)
                || String.IsNullOrWhiteSpace entry.Identity
                || String.IsNullOrWhiteSpace entry.Reason
                || entry.Assemblies.IsEmpty
                || entry.Assemblies
                   |> List.exists (fun pin -> String.IsNullOrWhiteSpace pin.Identity || not (digest pin.Digest))
            then
                invalidOp "BUILD005: Invalid reusable data contract.")

        let exclusions = excludedProjects document
        let exclusionFiles = exclusions |> List.map _.File

        if exclusionFiles.Length <> (Set.ofList exclusionFiles).Count then
            invalidOp "BUILD005: Duplicate project exclusion."

        exclusions
        |> List.iter (fun entry ->
            if
                not (localFile entry.File)
                || Path.GetExtension entry.File <> ".fsproj"
                || String.IsNullOrWhiteSpace entry.Reason
            then
                invalidOp "BUILD005: Invalid project exclusion.")

        let external = externalEntries document
        let externalPaths = external |> List.map _.Path

        if
            externalPaths.Length <> (Set.ofList externalPaths).Count
            || externalPaths
               |> List.exists (fun path ->
                   externalPaths
                   |> List.exists (fun other ->
                       path <> other && path.StartsWith(other + "/", StringComparison.Ordinal)))
        then
            invalidOp "BUILD005: Duplicate or overlapping external classification."

        external
        |> List.iter (fun entry ->
            if
                not (localFile entry.Path)
                || not (List.contains entry.Kind externalKinds)
                || String.IsNullOrWhiteSpace entry.Reason
            then
                invalidOp "BUILD005: Invalid external classification.")

        document

    let private structure root text =
        let document = decodeStructure text
        validateRepositoryStructure root document

        match document.Repository with
        | None -> ()
        | Some repository ->
            let repoRoot = repositoryRoot root document
            let shared = repository.SharedInputs |> List.map _.File |> Set.ofList

            let rec ancestors directory =
                if directory = repoRoot then
                    []
                else
                    (Path.GetDirectoryName directory |> External.required "repository.ancestor")
                    |> fun parent -> parent :: ancestors parent

            ancestors (Path.GetFullPath root)
            |> List.iter (fun directory ->
                let files = Directory.EnumerateFiles directory |> Seq.truncate 100001 |> Seq.toList

                if files.Length > 100000 then
                    invalidOp "BUILD005: Ancestor build-input inventory exceeds the supported limit."

                files
                |> List.filter (fun path ->
                    let name = Path.GetFileName path |> External.required "repository.ancestor-file"

                    List.contains
                        (name.ToLowerInvariant())
                        [ "global.json"
                          "nuget.config"
                          "directory.build.props"
                          "directory.build.targets"
                          "directory.packages.props" ])
                |> List.iter (fun path ->
                    let relative = Path.GetRelativePath(repoRoot, path).Replace('\\', '/')

                    if not (Set.contains relative shared) then
                        invalidOp ("BUILD005: Missing ancestor shared-input pin: " + relative)))

        validatePinnedImports root document
        document

    let readStructure root =
        File.ReadAllText(Path.Combine(root, "fdull.json")) |> structure root

    let validateExcludedProjects (entries: WorkspaceProjectExclusion list) =
        entries
        |> List.iter (fun entry ->
            if
                not (localFile entry.File)
                || Path.GetExtension entry.File <> ".fsproj"
                || [ '*'; '?'; '$'; '%'; '@'; ';'; ':' ]
                   |> List.exists (fun character -> entry.File.Contains character)
                || String.IsNullOrWhiteSpace entry.Reason
            then
                invalidOp "BUILD005: A project exclusion requires an exact workspace-relative .fsproj path and reason.")

        if entries.Length <> (entries |> List.map _.File |> Set.ofList).Count then
            invalidOp "BUILD005: Duplicate project exclusion."

    let validateExternal entries =
        let contains (parent: string) (child: string) =
            child = parent || child.StartsWith(parent + "/", StringComparison.Ordinal)

        entries
        |> List.iter (fun entry ->
            if
                not (localFile entry.Path)
                || not (List.contains entry.Kind externalKinds)
                || String.IsNullOrWhiteSpace entry.Reason
            then
                invalidOp "BUILD005: Invalid external workspace classification.")

        let paths = entries |> List.map _.Path

        if
            paths.Length <> (Set.ofList paths).Count
            || paths
               |> List.exists (fun path -> paths |> List.exists (fun other -> path <> other && contains other path))
        then
            invalidOp "BUILD005: Duplicate or overlapping external workspace classification."

    /// Validate one policy's own structure and pins; cross-policy edges are checked by readGraph.
    let private readWithSourceDrift allowSourceDrift root text =
        let root = Path.GetFullPath root
        let document = structure root text

        validateExternal (externalEntries document)
        validateExcludedProjects (excludedProjects document)

        for project in document.Projects do
            if not (validProject document.Version project) then
                invalidOp "BUILD005: Invalid workspace project assignment."

        let keys = document.Sources |> List.map _.File

        let contracts = dataContracts document

        for contract in contracts do
            let identity = contract.Identity.Split(" | ")

            if
                not (
                    document.Projects
                    |> List.exists (fun project -> project.File = contract.Project)
                )
                || identity.Length <> 2
                || identity |> Array.exists String.IsNullOrWhiteSpace
                || contract.Identity.Contains('*')
                || contract.Identity.Contains('?')
                || contract.Identity.StartsWith("source:", StringComparison.Ordinal)
                || String.IsNullOrWhiteSpace contract.Reason
                || contract.Assemblies.IsEmpty
                || contract.Assemblies
                   |> List.exists (fun pin ->
                       String.IsNullOrWhiteSpace pin.Identity
                       || pin.Identity.Contains('*')
                       || pin.Identity.Contains('?')
                       || not (digest pin.Digest))
                || contract.Assemblies.Length
                   <> (contract.Assemblies |> List.map _.Identity |> Set.ofList).Count
                || not (contract.Assemblies |> List.exists (fun pin -> pin.Identity = identity[0]))
            then
                invalidOp "BUILD005: Invalid reusable data contract or assembly fingerprint."

        if
            contracts.Length
            <> (contracts
                |> List.map (fun contract -> contract.Project, contract.Identity)
                |> Set.ofList)
                .Count
        then
            invalidOp "BUILD005: Duplicate reusable data contract."

        if
            document.Sources.Length
            <> (document.Sources
                |> List.map (fun source -> source.File, source.Project)
                |> Set.ofList)
                .Count
        then
            invalidOp "BUILD005: Duplicate workspace source assignment."

        for identities in [ document.Domains; document.Constructors ] do
            if
                identities.Length <> (Set.ofList identities).Count
                || identities |> List.exists String.IsNullOrWhiteSpace
            then
                invalidOp "BUILD005: Empty or duplicate domain/constructor identity."

        for source in document.Sources do
            if
                not (Set.contains source.Profile profiles)
                || not (validSource document.Version source.File)
                || not (localFile source.Project)
            then
                invalidOp "BUILD005: Invalid workspace source assignment."

            if not (localFile source.File) && not (shortestPath root source.File) then
                invalidOp (
                    "BUILD005: A source outside the workspace must be named by its shortest path from the workspace: "
                    + source.File
                )

            let current = SafetyPolicy.fileDigest (Path.Combine(root, source.File))

            if not allowSourceDrift && current <> source.Digest then
                invalidOp (
                    "BUILD005: Source changed since its exact contracts were reviewed: "
                    + source.File
                )

        if
            document.Inputs.IsEmpty
            || document.Inputs.Length
               <> (document.Inputs |> List.map _.File |> Set.ofList).Count
        then
            invalidOp "BUILD005: Missing or duplicate protected build inputs."

        for pin in document.Inputs do
            if
                not (localFile pin.File)
                || SafetyPolicy.fileDigest (Path.Combine(root, pin.File)) <> pin.Digest
            then
                invalidOp ("BUILD005: Protected build input differs: " + pin.File)

        match document.Repository with
        | None -> ()
        | Some repository ->
            let repoRoot = repositoryRoot root document

            for pin in repository.SharedInputs do
                if SafetyPolicy.fileDigest (Path.Combine(repoRoot, pin.File)) <> pin.Digest then
                    invalidOp ("BUILD005: Shared build input differs: " + pin.File)

        for entry in document.Capabilities do
            if
                entry.Kind = "warning"
                && Set.contains entry.Identity SafetyPolicy.requiredWarnings
            then
                invalidOp (
                    "BUILD005: The compiler preset requires warning "
                    + entry.Identity
                    + "; no policy can suppress it: "
                    + entry.File
                )

            if
                not (Set.contains entry.File (Set.ofList keys))
                || String.IsNullOrWhiteSpace entry.Owner
                || String.IsNullOrWhiteSpace entry.Identity
                || String.IsNullOrWhiteSpace entry.Reason
                || not (
                    List.contains entry.Kind [ "member"; "type"; "rule"; "capture"; "profile"; "attribute"; "warning" ]
                )
                || (entry.Kind = "warning"
                    && (entry.Owner <> "<file>" || not (SafetyPolicy.grantableWarning entry.Identity)))
                || (entry.Kind = "profile" && not (Set.contains entry.Identity profiles))
                || (entry.Kind = "capture" && not (validCaptureIdentity entry.Identity))
                || (List.contains entry.Kind [ "rule"; "capture" ]
                    && (not (entry.Identity.Contains(" | ", StringComparison.Ordinal))
                        || entry.Identity.StartsWith("BUILD", StringComparison.Ordinal)
                        || entry.Identity.StartsWith("ATTR", StringComparison.Ordinal)
                        || entry.Identity.StartsWith("FS", StringComparison.Ordinal)
                        || not (SafetyRules.knownDiagnostic (entry.Identity.Split(" | ")[0]))
                        || [ "DATA001"; "DATA005"; "MODEL001"; "MODEL002"; "MODEL003"; "EFFECT001" ]
                           |> List.exists (fun rule ->
                               entry.Identity.StartsWith(rule + " | ", StringComparison.Ordinal))))
            then
                invalidOp "BUILD005: Invalid or overbroad workspace capability."

        let assigned =
            document.Sources
            |> List.map (fun source -> source.File, source.Profile)
            |> Map.ofList

        let profileEntries =
            document.Capabilities |> List.filter (fun entry -> entry.Kind = "profile")

        if
            profileEntries.Length
            <> (profileEntries |> List.map (fun entry -> entry.File, entry.Owner) |> Set.ofList).Count
        then
            invalidOp "BUILD005: Conflicting declaration profiles."

        for entry in document.Capabilities do
            let effective =
                profileEntries
                |> List.tryFind (fun item -> item.File = entry.File && item.Owner = entry.Owner)
                |> Option.map _.Identity
                |> Option.defaultValue (Map.tryFind entry.File assigned |> Option.defaultValue "UNCLASSIFIED")

            if
                List.contains entry.Kind [ "rule"; "capture" ]
                && not (ruleReviewable effective (entry.Identity.Split(" | ")[0]))
            then
                invalidOp "BUILD005: Data and pure profiles cannot receive safety exemptions."

        if
            document.Capabilities.Length
            <> (document.Capabilities
                |> List.map (fun entry -> entry.File, entry.Owner, entry.Kind, entry.Identity)
                |> Set.ofList)
                .Count
        then
            invalidOp "BUILD005: Duplicate workspace capability."

        document

    let private dependencyRoot repoRoot (edge: WorkspaceRepositoryReference) =
        Path.Combine(repoRoot, edge.Policy)
        |> Path.GetDirectoryName
        |> External.required "repository.dependency-parent"
        |> Path.GetFullPath

    let private dependencyRoots root (document: WorkspacePolicyDocument) =
        match document.Repository with
        | None -> []
        | Some repository ->
            repository.References
            |> List.map (dependencyRoot (repositoryRoot root document))

    /// Load every reachable policy once, so service-level dependency cycles terminate.
    /// Each edge is then checked against the normalized pin of the bytes that were
    /// loaded, project-level cycles stay blocked, and every pin is re-read at the end.
    let private readGraph allowSourceDrift root =
        let budget =
            SafetyBudget(maximumSteps = 512, maximumDepth = 128, milliseconds = 30000)

        let root = Path.GetFullPath root
        let policyFile directory = Path.Combine(directory, "fdull.json")
        let text = File.ReadAllText(policyFile root)
        let document = readWithSourceDrift allowSourceDrift root text

        let changed directory =
            invalidOp (
                "BUILD005: Dependency policy changed while loading: "
                + Path.GetRelativePath(repositoryRoot root document, policyFile directory).Replace('\\', '/')
            )

        let rec load (loaded: Map<string, WorkspacePolicyDocument * string option>) pending =
            match pending with
            | [] -> loaded
            | next :: rest when Map.containsKey next loaded -> load loaded rest
            | next :: rest ->
                budget.Visit loaded.Count

                if loaded.Count >= 128 then
                    invalidOp "ARCH001: Cross-policy repository graph limit."

                let text, pin = WorkspacePolicyDigest.snapshot (policyFile next)
                let dependency = readWithSourceDrift false next text
                load (Map.add next (dependency, Some pin) loaded) (rest @ dependencyRoots next dependency)

        let loaded =
            load (Map.ofList [ root, (document, None) ]) (dependencyRoots root document)

        let edges =
            loaded
            |> Map.toList
            |> List.collect (fun (owner, (policy, _)) ->
                match policy.Repository with
                | None -> []
                | Some repository ->
                    let repoRoot = repositoryRoot owner policy

                    repository.References
                    |> List.map (fun edge -> owner, repoRoot, edge, dependencyRoot repoRoot edge))

        // A dependency cycle back to the root pins the same root text that was loaded.
        let rootPin =
            if edges |> List.exists (fun (_, _, _, target) -> target = root) then
                let current, pin = WorkspacePolicyDigest.snapshot (policyFile root)

                if current <> text then
                    changed root

                Some pin
            else
                None

        let pins =
            loaded
            |> Map.toList
            |> List.choose (fun (directory, (_, pin)) ->
                (if directory = root then rootPin else pin)
                |> Option.map (fun pin -> directory, pin))

        edges
        |> List.iter (fun (_, repoRoot, edge, target) ->
            let dependency =
                match Map.tryFind target loaded with
                | Some(dependency, _) -> dependency
                | None -> invalidOp "ARCH001: Cross-policy dependency was not loaded."

            if
                List.tryFind (fst >> (=) target) pins |> Option.map snd
                <> Some edge.PolicyDigest
            then
                invalidOp ("BUILD005: Dependency policy differs: " + edge.Policy)

            let project =
                Path.GetRelativePath(target, Path.Combine(repoRoot, edge.Target)).Replace('\\', '/')

            let owned =
                if implementationEdge edge then
                    Set.contains project (implementationProjects dependency)
                else
                    dependency.Projects
                    |> List.exists (fun item -> item.File = project && Some item.Profile = edge.Profile)

            if
                not owned
                || (dependency.Repository
                    |> Option.map (fun other ->
                        other.Root <> Path.GetRelativePath(target, repoRoot).Replace('\\', '/'))
                    |> Option.defaultValue true)
                || not dependency.Domains.IsEmpty
            then
                invalidOp "BUILD005: Cross-policy target or domain visibility differs.")

        let projectEdges =
            (loaded
             |> Map.toList
             |> List.collect (fun (owner, (policy, _)) ->
                 policy.Projects
                 |> List.collect (fun project ->
                     project.References
                     |> List.map (fun reference ->
                         Path.GetFullPath(Path.Combine(owner, project.File)),
                         Path.GetFullPath(Path.Combine(owner, reference))))))
            @ (edges
               |> List.map (fun (owner, repoRoot, edge, _) ->
                   Path.GetFullPath(Path.Combine(owner, edge.Project)),
                   Path.GetFullPath(Path.Combine(repoRoot, edge.Target))))
            |> List.groupBy fst
            |> List.map (fun (source, targets) -> source, List.map snd targets)
            |> Map.ofList

        let rec visit stack visited node =
            if Set.contains node stack then
                invalidOp "ARCH001: Repository project graph contains a cycle."
            elif Set.contains node visited then
                visited
            else
                Map.tryFind node projectEdges
                |> Option.defaultValue []
                |> List.fold (fun seen target -> visit (Set.add node stack) seen target) (Set.add node visited)

        // Without a cross-policy edge, the local graph checks own cycle reporting.
        if not edges.IsEmpty then
            projectEdges
            |> Map.toList
            |> List.map fst
            |> List.fold (visit Set.empty) Set.empty
            |> ignore

        pins
        |> List.iter (fun (directory, pin) ->
            if WorkspacePolicyDigest.file (policyFile directory) <> pin then
                changed directory)

        document

    let read root = readGraph false root

    /// Only authored source drift is allowed. Build fingerprints and policy structure remain exact.
    let readForReview root = readGraph true root

    let private region (r: range) =
        { File = r.FileName
          Start = r.StartLine, r.StartColumn
          End = r.EndLine, r.EndColumn }

    let context
        root
        project
        generated
        (references: SafetyInput list)
        (budget: SafetyBudget)
        (document: WorkspacePolicyDocument)
        (checkedProject: FSharpCheckProjectResults)
        (syntax: Map<string, SourceSyntax>)
        =
        let owners = ResizeArray<range * string>()
        let parameters = ResizeArray<range * string>()
        let observed = ResizeArray<WorkspaceUse>()

        let dataDigests =
            references
            |> List.map (fun input -> input.Path, lazy (DataContractPolicy.assemblyDigest input.Path))
            |> Map.ofList

        let relative file =
            Path.GetRelativePath(root, file).Replace('\\', '/')

        let rec declarations items =
            for item in items do
                budget.Visit 0

                match item with
                | FSharpImplementationFileDeclaration.Entity(entity, nested) ->
                    if not entity.IsNamespace then
                        let r = entity.DeclarationLocation

                        match Map.tryFind r.FileName syntax with
                        | Some source ->
                            let spans =
                                if entity.IsFSharpModule then
                                    source.Modules
                                else
                                    source.Types

                            for span in spans do
                                if
                                    (span.StartLine, span.StartColumn) <= (r.StartLine, r.StartColumn)
                                    && (r.EndLine, r.EndColumn) <= (span.EndLine, span.EndColumn)
                                then
                                    owners.Add(span, SafetyPolicy.entityName entity)
                        | None -> ()

                    declarations nested
                | FSharpImplementationFileDeclaration.MemberOrFunctionOrValue(memberInfo, arguments, body) when
                    not memberInfo.IsCompilerGenerated
                    ->
                    let start = memberInfo.DeclarationLocation
                    let bodyRange = body.Range

                    if memberInfo.IsConstructor then
                        for group in arguments do
                            for parameter in group do
                                if not parameter.IsCompilerGenerated then
                                    parameters.Add(parameter.DeclarationLocation, parameter.DisplayName)

                    let sourceRange =
                        Map.tryFind start.FileName syntax
                        |> Option.bind (fun source ->
                            source.Bindings
                            |> List.filter (fun span ->
                                (span.StartLine, span.StartColumn) <= (start.StartLine, start.StartColumn)
                                && (start.EndLine, start.EndColumn) <= (span.EndLine, span.EndColumn))
                            |> List.sortBy (fun span ->
                                span.EndLine - span.StartLine, span.EndColumn - span.StartColumn)
                            |> List.tryHead)
                        |> Option.defaultValue (
                            Range.mkRange bodyRange.FileName (Position.mkPos start.StartLine 0) bodyRange.End
                        )

                    owners.Add(sourceRange, memberInfo.FullName)
                | FSharpImplementationFileDeclaration.MemberOrFunctionOrValue _ -> ()
                | FSharpImplementationFileDeclaration.InitAction _ -> ()

        for file in checkedProject.AssemblyContents.ImplementationFiles do
            declarations file.Declarations

        let ownerIndex = SafetyRanges.create budget.Visit (fun (r, _) -> region r) owners

        let captureIdentityFor (field: FSharpField) =
            let location = field.DeclarationLocation

            match Map.tryFind location.FileName syntax, field.DeclaringEntity with
            | Some source, Some entity when field.IsCompilerGenerated ->
                let within (outer: range) (inner: range) =
                    outer.FileName = inner.FileName
                    && (outer.StartLine, outer.StartColumn) <= (inner.StartLine, inner.StartColumn)
                    && (inner.EndLine, inner.EndColumn) <= (outer.EndLine, outer.EndColumn)

                let container =
                    source.Types
                    |> List.filter (fun r ->
                        budget.Visit 0
                        within r location)
                    |> List.sortBy (fun r -> r.EndLine - r.StartLine, r.EndColumn - r.StartColumn)
                    |> List.tryHead

                let named =
                    match container with
                    | Some r -> source.NamedBindings |> List.filter (fun binding -> within r binding.NameRange)
                    | None -> invalidOp "BUILD003: A generated capture has no unambiguous authored type declaration."

                let bindings =
                    named
                    |> List.filter (fun binding ->
                        budget.Visit 0
                        binding.NameRange = location)

                let parameterNames =
                    parameters
                    |> Seq.filter (fun (r, _) ->
                        budget.Visit 0
                        r = location)
                    |> Seq.map snd
                    |> Seq.toList

                let properties =
                    source.AutoProperties
                    |> List.filter (fun property ->
                        budget.Visit 0

                        container |> Option.exists (fun r -> within r property.NameRange)
                        && within property.Range location)

                let path (binding: SourceBinding) =
                    let parents =
                        named
                        |> List.filter (fun parent ->
                            budget.Visit 0

                            parent.Range <> binding.Range
                            && parent.Range.FileName = location.FileName
                            && (parent.Range.StartLine, parent.Range.StartColumn)
                               <= (binding.NameRange.StartLine, binding.NameRange.StartColumn)
                            && (binding.NameRange.EndLine, binding.NameRange.EndColumn)
                               <= (parent.Range.EndLine, parent.Range.EndColumn))
                        |> List.sortByDescending (fun parent ->
                            parent.Range.EndLine - parent.Range.StartLine,
                            parent.Range.EndColumn - parent.Range.StartColumn)
                        |> List.map _.Name

                    [ SafetyPolicy.entityName entity; "binding" ] @ parents @ [ binding.Name ]

                match bindings, parameterNames with
                | [ binding ], [] ->
                    let identity = path binding

                    if
                        named |> List.filter (fun candidate -> path candidate = identity) |> List.length
                        <> 1
                    then
                        invalidOp
                            "BUILD003: Captured bindings have an ambiguous authored identity; use distinct binding names."

                    Some identity
                | [], [ name ] -> Some [ SafetyPolicy.entityName entity; "parameter"; name ]
                | [], [] ->
                    match properties with
                    | [ property ] -> Some [ SafetyPolicy.entityName entity; "property"; property.Name ]
                    | _ ->
                        invalidOp (
                            sprintf
                                "BUILD003: Generated capture %s.%s at %s(%d,%d) maps to %d authored auto properties; use an unambiguous named binding, parameter or auto property."
                                (SafetyPolicy.entityName entity)
                                field.DisplayName
                                (relative location.FileName)
                                location.StartLine
                                (location.StartColumn + 1)
                                properties.Length
                        )
                | _ ->
                    invalidOp (
                        sprintf
                            "BUILD003: Generated capture %s.%s at %s(%d,%d) maps to %d authored bindings and %d constructor parameters; use an unambiguous named binding or parameter."
                            (SafetyPolicy.entityName entity)
                            field.DisplayName
                            (relative location.FileName)
                            location.StartLine
                            (location.StartColumn + 1)
                            bindings.Length
                            parameterNames.Length
                    )
            | Some _, None when field.IsCompilerGenerated ->
                invalidOp "BUILD003: A generated capture has no resolved declaring type."
            | _ -> None

        let owner r =
            ownerIndex.Enclosing(region r)
            |> List.sortBy (fun (r, _) -> r.EndLine - r.StartLine, r.EndColumn - r.StartColumn)
            |> List.tryHead
            |> Option.map snd
            |> Option.defaultValue "<declarations>"

        let assignments =
            document.Sources |> List.map (fun source -> source.File, source) |> Map.ofList

        let permissions =
            document.Capabilities
            |> List.map (fun entry -> entry.File, entry.Owner, entry.Kind, entry.Identity)
            |> Set.ofList

        let profileAssignments =
            document.Capabilities
            |> List.filter (fun entry -> entry.Kind = "profile")
            |> List.map (fun entry -> (entry.File, entry.Owner), entry.Identity)
            |> Map.ofList

        let constructors = Set.ofList document.Constructors

        let profile (r: range) =
            if Set.contains r.FileName generated then
                "GUARD_TOOLING"
            else
                let file = relative r.FileName

                match Map.tryFind file assignments with
                | Some source when source.Project = relative project ->
                    let scope = owner r

                    match Map.tryFind (file, scope) profileAssignments with
                    | None -> source.Profile
                    | Some profile ->
                        observed.Add
                            { File = file
                              Owner = scope
                              Kind = "profile"
                              Identity = profile }

                        profile
                | Some _
                | None -> "UNCLASSIFIED"

        let allowedIn scope kind identity (r: range) =
            let useSite =
                { File = relative r.FileName
                  Owner = scope
                  Kind = kind
                  Identity = identity }

            observed.Add useSite

            Set.contains (useSite.File, useSite.Owner, kind, identity) permissions

        let allowed kind identity r = allowedIn (owner r) kind identity r

        let xunitV3Generated =
            generated |> Set.exists WorkspaceGenerated.isXunitDefaultReporters

        let aspireGenerated =
            generated |> Set.exists WorkspaceGenerated.isAspireProjectMetadata

        let generatedMemberAllowed (r: range) (memberInfo: FSharpMemberOrFunctionOrValue) =
            let identity = memberInfo.Assembly.QualifiedName + " | " + memberInfo.XmlDocSig

            Set.contains r.FileName generated
            && ((WorkspaceGenerated.isAspireProjectMetadata r.FileName
                 && identity = "Aspire.Hosting, Version=13.6.5.0, Culture=neutral, PublicKeyToken=cc7b13ffcd2ddd51 | M:Aspire.Hosting.IProjectMetadata.get_ProjectPath")
                || (WorkspaceGenerated.isTestingPlatformExtensions r.FileName
                    && List.contains
                        identity
                        [ "Microsoft.Testing.Extensions.MSBuild, Version=1.8.4.0, Culture=neutral, PublicKeyToken=b03f5f7f11d50a3a | M:Microsoft.Testing.Platform.MSBuild.TestingPlatformBuilderHook.AddExtensions(Microsoft.Testing.Platform.Builder.ITestApplicationBuilder,System.String[])"
                          "Microsoft.VisualStudio.TestPlatform.Extension.JUnit.Xml.TestLogger, Version=7.0.1.0, Culture=neutral, PublicKeyToken=49effd6976780fee | M:Spekt.TestReporter.JUnit.TestingPlatformBuilderHook.AddExtensions(Microsoft.Testing.Platform.Builder.ITestApplicationBuilder,System.String[])" ])
                || (WorkspaceGenerated.isXunitEntryPoint r.FileName
                    && List.contains
                        identity
                        [ "FSharp.Core, Version=10.0.0.0, Culture=neutral, PublicKeyToken=b03f5f7f11d50a3a | M:Microsoft.FSharp.Collections.ArrayModule.Exists``1(Microsoft.FSharp.Core.FSharpFunc{``0,System.Boolean},``0[])"
                          "FSharp.Core, Version=10.1.0.0, Culture=neutral, PublicKeyToken=b03f5f7f11d50a3a | M:Microsoft.FSharp.Collections.ArrayModule.Exists``1(Microsoft.FSharp.Core.FSharpFunc{``0,System.Boolean},``0[])"
                          "System.Runtime, Version=10.0.0.0, Culture=neutral, PublicKeyToken=b03f5f7f11d50a3a | M:System.Runtime.CompilerServices.TaskAwaiter`1.GetResult"
                          "System.Runtime, Version=10.0.0.0, Culture=neutral, PublicKeyToken=b03f5f7f11d50a3a | M:System.Threading.Tasks.Task`1.GetAwaiter"
                          "xunit.v3.runner.inproc.console, Version=3.1.0.0, Culture=neutral, PublicKeyToken=8d05b1bb7a6fdb6c | M:Xunit.Runner.InProc.SystemConsole.TestingPlatform.TestPlatformTestFramework.RunAsync(System.String[],System.Action{Microsoft.Testing.Platform.Builder.ITestApplicationBuilder,System.String[]})"
                          "xunit.v3.runner.inproc.console, Version=3.1.0.0, Culture=neutral, PublicKeyToken=8d05b1bb7a6fdb6c | M:Xunit.Runner.InProc.SystemConsole.ConsoleRunner.Run(System.String[])" ]))

        // A version-three policy is a Bazel workspace. Its one generated source is rules_dotnet's version
        // file, which calls nothing, and the MSBuild profiles above never apply to it.
        let bazel = document.Version = 3

        let memberAllowed (r: range) (memberInfo: FSharpMemberOrFunctionOrValue) =
            if
                not bazel
                && (generatedMemberAllowed r memberInfo
                    || (Set.contains r.FileName generated
                        && memberInfo.Assembly.QualifiedName = "System.Runtime, Version=10.0.0.0, Culture=neutral, PublicKeyToken=b03f5f7f11d50a3a"
                        && memberInfo.XmlDocSig = "P:System.Runtime.Versioning.TargetFrameworkAttribute.FrameworkDisplayName"))
            then
                true
            else
                allowed "member" (memberInfo.Assembly.QualifiedName + " | " + memberInfo.XmlDocSig) r

        let typeIdentity (entity: FSharpEntity) =
            let identity =
                if String.IsNullOrWhiteSpace entity.Assembly.QualifiedName then
                    let location = entity.DeclarationLocation
                    "source:" + relative location.FileName
                else
                    entity.Assembly.QualifiedName

            identity + " | " + SafetyPolicy.entityName entity

        let typeAllowed r entity = allowed "type" (typeIdentity entity) r

        let dataAllowed (r: range) (entity: FSharpEntity) =
            let projectName = relative project
            let identity = typeIdentity entity

            dataContracts document
            |> List.tryFind (fun contract -> contract.Project = projectName && contract.Identity = identity)
            |> Option.map (fun contract ->
                observed.Add
                    { File = relative r.FileName
                      Owner = projectName
                      Kind = "data"
                      Identity = identity }

                fun (nested: FSharpEntity) ->
                    let local =
                        if String.IsNullOrWhiteSpace nested.Assembly.QualifiedName then
                            let location = nested.DeclarationLocation

                            document.Sources
                            |> List.exists (fun source ->
                                source.Project = projectName
                                && Path.GetFullPath(source.File, root) = location.FileName)
                        else
                            false

                    if not local then
                        let assembly = nested.Assembly

                        let reference =
                            assembly.FileName
                            |> Option.bind (fun file -> references |> List.tryFind (fun input -> input.Path = file))

                        let pin =
                            contract.Assemblies
                            |> List.tryFind (fun pin -> pin.Identity = assembly.QualifiedName)

                        match reference, pin with
                        | Some reference, Some pin when (Map.find reference.Path dataDigests).Value = pin.Digest ->
                            observed.Add
                                { File = relative r.FileName
                                  Owner = projectName
                                  Kind = "data-assembly"
                                  Identity = identity + " | " + pin.Identity }
                        | _ ->
                            let expected = pin |> Option.map _.Digest |> Option.defaultValue "missing pin"

                            let actual =
                                reference
                                |> Option.map (fun reference -> (Map.find reference.Path dataDigests).Value)
                                |> Option.defaultValue "missing compiler reference"

                            invalidOp (
                                "BUILD005: Reusable data contract assembly is missing or changed: "
                                + assembly.QualifiedName
                                + " (reviewed="
                                + expected
                                + ", current="
                                + actual
                                + ")"
                            ))

        let constructorIdentity (memberInfo: FSharpMemberOrFunctionOrValue) =
            let location = memberInfo.DeclarationLocation

            relative location.FileName
            + " | "
            + memberInfo.Assembly.QualifiedName
            + " | "
            + memberInfo.XmlDocSig
            + " -> "
            + memberInfo.FullType.Format(FSharpDisplayContext.Empty)

        // Attribute arguments resolve through one range index of the project's symbol
        // uses; scanning every use per argument made attribute-heavy sources quadratic.
        let attributeSymbols =
            lazy
                (checkedProject.GetAllUsesOfAllSymbols()
                 |> SafetyRanges.create budget.Visit (fun (useSite: FSharpSymbolUse) -> region useSite.Range))

        let enumArgument (r: range) =
            attributeSymbols.Value.Inside(region r)
            |> List.choose (fun useSite ->
                budget.Visit 0

                match useSite.Symbol with
                | :? FSharpField as field when field.IsLiteral ->
                    match field.DeclaringEntity, field.LiteralValue with
                    | Some declaring, Some(:? int32 as value) when declaring.IsEnum ->
                        Some(
                            "enum:"
                            + Codec.encode
                                [ declaring.Assembly.QualifiedName
                                  SafetyPolicy.entityName declaring
                                  field.Name
                                  string value ]
                        )
                    | _ -> None
                | _ -> None)
            |> List.distinct
            |> function
                | [ identity ] -> Some identity
                | _ -> None

        let exactSymbol (r: range) select =
            attributeSymbols.Value.Inside(region r)
            |> List.choose (fun useSite ->
                budget.Visit 0

                if useSite.Range = r then select useSite.Symbol else None)
            |> List.distinct
            |> function
                | [ identity ] -> Some identity
                | _ -> None

        let intrinsic signature (identifier: Ident) =
            exactSymbol identifier.idRange (fun symbol ->
                match symbol with
                | :? FSharpMemberOrFunctionOrValue as memberInfo when
                    SafetyPolicy.isCoreIdentity memberInfo.Assembly.QualifiedName
                    && memberInfo.XmlDocSig = signature
                    ->
                    Some(memberInfo.Assembly.QualifiedName + " | " + memberInfo.XmlDocSig)
                | _ -> None)

        let typeofArgument (identifier: Ident) (target: SynType) =
            match target with
            | SynType.LongIdent _ ->
                match intrinsic "M:Microsoft.FSharp.Core.Operators.TypeOf``1" identifier with
                | None -> None
                | Some intrinsicIdentity ->
                    exactSymbol target.Range (fun symbol ->
                        match symbol with
                        | :? FSharpEntity as entity ->
                            Some("typeof:" + Codec.encode [ intrinsicIdentity; typeIdentity entity ])
                        | _ -> None)
            | _ -> None

        let nameofArgument (identifier: Ident) (target: SynExpr) =
            match target with
            | SynExpr.Ident _
            | SynExpr.LongIdent _ ->
                match intrinsic "M:Microsoft.FSharp.Core.Operators.NameOf``1(``0)" identifier with
                | None -> None
                | Some intrinsicIdentity ->
                    exactSymbol target.Range (fun symbol ->
                        match symbol with
                        | :? FSharpMemberOrFunctionOrValue as memberInfo ->
                            let origin =
                                if String.IsNullOrWhiteSpace memberInfo.Assembly.QualifiedName then
                                    let location = memberInfo.DeclarationLocation
                                    "source:" + relative location.FileName
                                else
                                    memberInfo.Assembly.QualifiedName

                            Some(
                                "nameof:"
                                + Codec.encode
                                    [ intrinsicIdentity
                                      origin + " | " + memberInfo.XmlDocSig
                                      memberInfo.DisplayName ]
                            )
                        | :? FSharpField as field ->
                            field.DeclaringEntity
                            |> Option.map (fun entity ->
                                "nameof:"
                                + Codec.encode
                                    [ intrinsicIdentity
                                      typeIdentity entity + " | field:" + field.Name
                                      field.Name ])
                        | _ -> None)
            | _ -> None

        let literalArgument (r: range) =
            exactSymbol r (fun symbol ->
                match symbol with
                | :? FSharpMemberOrFunctionOrValue as memberInfo ->
                    let value =
                        memberInfo.LiteralValue
                        |> Option.bind (fun value ->
                            match value with
                            | :? string as text -> Some("string:" + Codec.encode text)
                            | :? bool as flag -> Some("bool:" + string flag)
                            | :? int32 as number -> Some("int32:" + string number)
                            | _ -> None)

                    value
                    |> Option.map (fun value ->
                        let origin =
                            if String.IsNullOrWhiteSpace memberInfo.Assembly.QualifiedName then
                                let location = memberInfo.DeclarationLocation
                                "source:" + relative location.FileName
                            else
                                memberInfo.Assembly.QualifiedName

                        "literal:"
                        + Codec.encode [ origin + " | " + memberInfo.XmlDocSig; memberInfo.DisplayName; value ])
                | _ -> None)

        let namedProperty (entity: FSharpEntity) (identifier: Ident) =
            exactSymbol identifier.idRange (fun symbol ->
                match symbol with
                | :? FSharpMemberOrFunctionOrValue as memberInfo when memberInfo.IsProperty ->
                    match memberInfo.DeclaringEntity with
                    | Some declaring when typeIdentity declaring = typeIdentity entity -> Some identifier.idText
                    | _ -> None
                | _ -> None)

        let attributeIdentity (attribute: SynAttribute) (entity: FSharpEntity) =
            let rec argument expression =
                match expression with
                | SynExpr.Paren(expression, _, _, _)
                | SynExpr.Typed(expression, _, _) -> argument expression
                | SynExpr.Const(SynConst.Unit, _) -> Some "unit"
                | SynExpr.Const(SynConst.String(value, _, _), _) -> Some("string:" + Codec.encode value)
                | SynExpr.Const(SynConst.Bool value, _) -> Some("bool:" + string value)
                | SynExpr.Const(SynConst.Int32 value, _) -> Some("int32:" + string value)
                | SynExpr.Ident identifier ->
                    enumArgument identifier.idRange
                    |> Option.orElseWith (fun () -> literalArgument identifier.idRange)
                | SynExpr.LongIdent(_, _, _, r) -> enumArgument r |> Option.orElseWith (fun () -> literalArgument r)
                | SynExpr.TypeApp(SynExpr.Ident identifier, _, [ target ], _, _, _, _) ->
                    typeofArgument identifier target
                | SynExpr.App(_, _, SynExpr.Ident identifier, target, _) -> nameofArgument identifier target
                | SynExpr.ArrayOrListComputed(true, elements, _) ->
                    let rec flatten expression =
                        match expression with
                        | SynExpr.Sequential(_, _, first, second, _, _) -> flatten first @ flatten second
                        | item -> [ item ]

                    let values = flatten elements

                    if values.IsEmpty || values.Length > 16 then
                        None
                    else
                        let encoded = values |> List.map argument

                        if encoded |> List.exists Option.isNone then
                            None
                        else
                            Some("array:" + Codec.encode (encoded |> List.choose id))
                | SynExpr.App(_,
                              _,
                              SynExpr.App(_,
                                          _,
                                          SynExpr.LongIdent(_, SynLongIdent([ op ], _, _), _, _),
                                          SynExpr.Ident name,
                                          _),
                              value,
                              _) when op.idText = "op_Equality" ->
                    match namedProperty entity name, argument value with
                    | Some name, Some encoded -> Some("named:" + Codec.encode [ name; encoded ])
                    | _ -> None
                | SynExpr.Tuple(_, expressions, _, _) ->
                    let arguments = expressions |> List.map argument

                    if arguments |> List.exists Option.isNone then
                        None
                    else
                        arguments |> List.choose id |> Codec.encode |> Some
                | _ -> None

            argument attribute.ArgExpr
            |> Option.map (fun arguments ->
                entity.Assembly.QualifiedName
                + " | "
                + SafetyPolicy.entityName entity
                + " | "
                + (attribute.Target |> Option.map _.idText |> Option.defaultValue "")
                + " | "
                + arguments)

        let generatedPermission rule (r: range) symbol =
            let normalized = r.FileName.Replace('\\', '/')

            (rule = "ATTR001"
             && List.contains
                 symbol
                 [ "System.Reflection.AssemblyCompanyAttribute"
                   "System.Reflection.AssemblyCopyrightAttribute"
                   "System.Reflection.AssemblyDescriptionAttribute"
                   "System.Reflection.AssemblyConfigurationAttribute"
                   "System.Reflection.AssemblyFileVersionAttribute"
                   "System.Reflection.AssemblyInformationalVersionAttribute"
                   "System.Reflection.AssemblyProductAttribute"
                   "System.Reflection.AssemblyTitleAttribute"
                   "System.Reflection.AssemblyVersionAttribute"
                   "System.Runtime.Versioning.TargetFrameworkAttribute" ])
            || ((xunitV3Generated || aspireGenerated)
                && normalized.EndsWith(".AssemblyInfo.fs", StringComparison.Ordinal)
                && rule = "ATTR001"
                && symbol = "System.Reflection.AssemblyMetadataAttribute")
            || (rule = "ATTR001"
                && normalized.EndsWith(".MvcApplicationPartsAssemblyInfo.fs", StringComparison.Ordinal)
                && symbol = "Microsoft.AspNetCore.Mvc.ApplicationParts.ApplicationPartAttribute")
            || (WorkspaceGenerated.isAspireProjectMetadata r.FileName
                && ((rule = "ATTR001" && symbol = "System.Diagnostics.DebuggerDisplayAttribute")
                    || (rule = "MODEL001"
                        && (not (String.IsNullOrWhiteSpace symbol)
                            && (not (symbol.Contains(" -> ", StringComparison.Ordinal))
                                || symbol.StartsWith("``.ctor`` -> Projects.", StringComparison.Ordinal)
                                || symbol.StartsWith("_ -> Projects.", StringComparison.Ordinal)
                                || symbol.StartsWith("this -> Projects.", StringComparison.Ordinal)
                                || symbol.StartsWith("ProjectPath -> Projects.", StringComparison.Ordinal))))))
            || (WorkspaceGenerated.isXunitDefaultReporters r.FileName
                && ((rule = "ATTR001"
                     && symbol = "Xunit.Runner.Common.RegisterRunnerReporterAttribute")
                    || (rule = "REFL001" && symbol = "Microsoft.FSharp.Core.Operators.typeof")))
            || (WorkspaceGenerated.isTestingPlatformExtensions r.FileName
                && ((rule = "ATTR001"
                     && List.contains
                         symbol
                         [ "System.Diagnostics.CodeAnalysis.ExcludeFromCodeCoverageAttribute"
                           "System.Runtime.CompilerServices.ExtensionAttribute" ])
                    || (rule = "MODEL001"
                        && (symbol = "SelfRegisteredExtensions"
                            || symbol.EndsWith(".SelfRegisteredExtensions", StringComparison.Ordinal)
                            || symbol.StartsWith("AddSelfRegisteredExtensions.0 -> ", StringComparison.Ordinal)
                            || symbol.StartsWith("builder -> ", StringComparison.Ordinal)))
                    || (rule = "MUT008"
                        && List.contains symbol [ "AddSelfRegisteredExtensions.1"; "args" ])))
            || (WorkspaceGenerated.isXunitEntryPoint r.FileName
                && ((rule = "ATTR001"
                     && List.contains
                         symbol
                         [ "Microsoft.FSharp.Core.EntryPointAttribute"
                           "System.Diagnostics.CodeAnalysis.ExcludeFromCodeCoverageAttribute" ])
                    || (rule = "MUT008" && List.contains symbol [ "main"; "args"; "a" ])
                    || (rule = "MODEL001"
                        && symbol = "b -> Microsoft.Testing.Platform.Builder.ITestApplicationBuilder")))
            || (normalized.EndsWith(
                    "/microsoft.net.test.sdk/17.14.1/build/net8.0/Microsoft.NET.Test.Sdk.Program.fs",
                    StringComparison.OrdinalIgnoreCase
                )
                && ((rule = "ATTR001" && symbol = "Microsoft.FSharp.Core.EntryPointAttribute")
                    || (rule = "ATTR004"
                        && symbol = "Microsoft.VisualStudio.TestPlatform.TestSDKAutoGeneratedCode")
                    || (rule = "MUT008" && symbol = "main")))

        let rulesDotnetPermission rule (r: range) symbol =
            WorkspaceGenerated.isRulesDotnetVersion r.FileName
            && rule = "ATTR001"
            && List.contains
                symbol
                [ "System.Reflection.AssemblyFileVersionAttribute"
                  "System.Reflection.AssemblyInformationalVersionAttribute"
                  "System.Reflection.AssemblyVersionAttribute" ]

        let context =
            { Project = project
              Profile = profile
              Permit =
                fun rule r symbol contract ->
                    if
                        Set.contains r.FileName generated
                        && (if bazel then
                                rulesDotnetPermission rule r symbol
                            else
                                generatedPermission rule r symbol)
                    then
                        true
                    else
                        match contract with
                        | Some(CaptureContract(sourcePath, payloadPath)) ->
                            allowed "capture" (captureIdentity rule (sourcePath, payloadPath)) r
                        // The syntax check names the warning of an exact `#nowarn "<number>"` line.
                        | None when rule = "BUILD001" && SafetyPolicy.grantableWarning symbol ->
                            allowedIn "<file>" "warning" symbol r
                        | _ -> allowed "rule" (rule + " | " + symbol) r
              Capture = captureIdentityFor
              Member = memberAllowed
              Type = typeAllowed
              Data = dataAllowed
              Domain = fun entity -> List.contains (SafetyPolicy.entityName entity) document.Domains
              Constructor =
                fun memberInfo ->
                    let location = memberInfo.DeclarationLocation
                    let identity = constructorIdentity memberInfo

                    observed.Add
                        { File = relative location.FileName
                          Owner = memberInfo.FullName
                          Kind = "constructor"
                          Identity = identity }

                    Set.contains identity constructors
              Attribute =
                fun attribute entity ->
                    match attributeIdentity attribute entity with
                    | None -> false
                    | Some identity ->
                        allowedIn
                            (if attribute.Target |> Option.exists (fun target -> target.idText = "assembly") then
                                 "<assembly>"
                             else
                                 owner attribute.Range)
                            "attribute"
                            identity
                            attribute.Range }

        let describe (diagnostic: SafetyDiagnostic) (r: range) contract =
            let scope = owner r

            let kind, identity =
                match contract with
                | Some(TypeContract entity) -> "type", typeIdentity entity
                | Some(DataContract entity) -> "data", typeIdentity entity
                | Some(CaptureContract(sourcePath, payloadPath)) ->
                    "capture", captureIdentity diagnostic.Rule (sourcePath, payloadPath)
                | Some(MemberContract memberInfo) ->
                    "member", memberInfo.Assembly.QualifiedName + " | " + memberInfo.XmlDocSig
                | Some(ConstructorContract memberInfo) -> "constructor", constructorIdentity memberInfo
                | Some(AttributeContract(attribute, entity)) ->
                    match attributeIdentity attribute entity with
                    | Some identity -> "attribute", identity
                    | None -> "source", diagnostic.Symbol
                | None when diagnostic.Rule = "BUILD001" && SafetyPolicy.grantableWarning diagnostic.Symbol ->
                    "warning", diagnostic.Symbol
                | None -> "rule", diagnostic.Rule + " | " + diagnostic.Symbol

            { Diagnostic = diagnostic
              Owner =
                match contract with
                | Some(AttributeContract(attribute, _)) when
                    attribute.Target |> Option.exists (fun target -> target.idText = "assembly")
                    ->
                    "<assembly>"
                | _ when kind = "warning" -> "<file>"
                | _ -> scope
              Kind = kind
              Identity = identity
              Resolution = reviewResolution diagnostic.Profile diagnostic.Rule kind }

        context, (fun () -> observed |> Seq.distinct |> Seq.sort |> Seq.toList), describe

/// The policy entries one project's analysis can observe: the project's own sources and
/// the capabilities keyed to them. Every other section stays whole.
module WorkspaceSlice =
    let create project (document: WorkspacePolicyDocument) =
        let sources =
            document.Sources |> List.filter (fun source -> source.Project = project)

        let files = sources |> List.map _.File |> Set.ofList

        { document with
            Sources = sources
            Capabilities =
                document.Capabilities
                |> List.filter (fun entry -> Set.contains entry.File files) }

    let digest project document =
        create project document
        |> Codec.encode
        |> System.Text.Encoding.UTF8.GetBytes
        |> SafetyPolicy.digest
