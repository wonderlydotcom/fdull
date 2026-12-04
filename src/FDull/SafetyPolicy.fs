namespace FDull

open System
open System.IO
open System.Security.Cryptography
open System.Text
open System.Text.Json
open FSharp.Compiler.Diagnostics
open FSharp.Compiler.Symbols

type SafetyDiagnostic =
    { Rule: string
      Severity: string
      File: string
      StartLine: int
      StartColumn: int
      EndLine: int
      EndColumn: int
      Project: string
      Profile: string
      Symbol: string
      Message: string
      Alternative: string
      Policy: string }

type SafetyInput = { Path: string; Digest: string }

type SafetyReport =
    { Policy: string
      Tool: string
      Complete: bool
      ExitCode: int
      Sources: SafetyInput list
      References: SafetyInput list
      Arguments: string list
      Diagnostics: SafetyDiagnostic list }

/// The policy is shipped inside the platform compiler. App/instance files cannot
/// change profiles, select another policy, register helpers, or suppress a rule.
module SafetyPolicy =
    // In the pinned FCS version, the anonymous-record metadata link check is
    // inverted. FS3186 can report healthy linked nodes and miss unlinked ones.
    // Keep compiler errors and typed-analysis failures as blockers.
    let optionalCompilerWarning (diagnostic: FSharpDiagnostic) =
        diagnostic.Severity = FSharpDiagnosticSeverity.Warning
        && diagnostic.ErrorNumber = 3186

    let version = "fdull.strict.v1"

    let fcsIdentity =
        "FSharp.Compiler.Service, Version=43.12.201.0, Culture=neutral, PublicKeyToken=b03f5f7f11d50a3a"

    let coreIdentity =
        "FSharp.Core, Version=10.1.0.0, Culture=neutral, PublicKeyToken=b03f5f7f11d50a3a"

    let compatibleCoreIdentities =
        [ "FSharp.Core, Version=10.0.0.0, Culture=neutral, PublicKeyToken=b03f5f7f11d50a3a"
          coreIdentity ]

    let isCoreIdentity identity =
        List.contains identity compatibleCoreIdentities

    /// The framework a net10.0 target compiles against, and the version the API catalog names.
    let runtimeIdentity =
        "System.Runtime, Version=10.0.0.0, Culture=neutral, PublicKeyToken=b03f5f7f11d50a3a"

    /// A Bazel workspace may target net11.0, whose reference assemblies carry version 11.0.0.0. The
    /// pinned SDK of an MSBuild workspace never produces that identity.
    let compatibleRuntimeIdentities =
        [ runtimeIdentity
          "System.Runtime, Version=11.0.0.0, Culture=neutral, PublicKeyToken=b03f5f7f11d50a3a" ]

    let frameworkIdentities =
        set (
            compatibleRuntimeIdentities
            @ [ "netstandard, Version=2.1.0.0, Culture=neutral, PublicKeyToken=cc7b13ffcd2ddd51"
                "System.Collections, Version=10.0.0.0, Culture=neutral, PublicKeyToken=b03f5f7f11d50a3a"
                "System.Collections, Version=11.0.0.0, Culture=neutral, PublicKeyToken=b03f5f7f11d50a3a" ]
        )

    let compilerFlags =
        [ "--nologo"
          "--target:library"
          "--targetprofile:netcore"
          "--noframework"
          "--langversion:10.0"
          "--warnaserror+"
          "--warn:5"
          "--checknulls+"
          "--warnon:21,22,52,1178,1182,3180,3218,3391,3395,3559,3570,3579,3582,3878"
          "--deterministic+"
          "--checked+"
          "--nocopyfsharpcore" ]

    /// Warnings no policy entry can suppress in a source file: each warning the preset's `--warnon`
    /// turns on, FS0025, which must stay an error, and the nullness warnings of `--checknulls+`.
    let requiredWarnings =
        compilerFlags
        |> List.filter (fun flag -> flag.StartsWith("--warnon:", StringComparison.Ordinal))
        |> List.collect (fun flag -> flag.Substring(9).Split(',') |> Array.toList)
        |> List.append [ "25"; "3261"; "3262"; "3263"; "3264"; "3265" ]
        |> Set.ofList

    let private warningNumber (text: string) =
        text.Length >= 1
        && text.Length <= 5
        && not (text.StartsWith("0", StringComparison.Ordinal))
        && text |> Seq.forall Char.IsAsciiDigit

    /// The warning a source line suppresses when the whole line is `#nowarn "<number>"`, with one warning
    /// number of one to five digits and no leading zero. Every other spelling names no warning.
    let suppressedWarning (line: string) =
        let prefix = "#nowarn \""

        if
            line.Length > prefix.Length + 1
            && line.StartsWith(prefix, StringComparison.Ordinal)
            && line.EndsWith("\"", StringComparison.Ordinal)
        then
            let number = line.Substring(prefix.Length, line.Length - prefix.Length - 1)
            if warningNumber number then Some number else None
        else
            None

    /// Whether a policy entry with Kind=warning can grant `#nowarn "<number>"` in one file.
    let grantableWarning number =
        warningNumber number && not (Set.contains number requiredWarnings)

    let digest (bytes: byte array) =
        "sha256:" + Convert.ToHexStringLower(SHA256.HashData bytes)

    let fileDigest path =
        use stream = File.OpenRead path
        "sha256:" + Convert.ToHexStringLower(SHA256.HashData stream)

    let arguments references directory (output: string) =
        compilerFlags
        @ [ "--debug:embedded"
            "--pdb:/_/product/" + Path.ChangeExtension(Path.GetFileName output, ".pdb")
            "--pathmap:" + directory + "=/_/product"
            "--out:" + output ]
        @ (references |> List.map (fun reference -> "-r:" + reference))

    let private readCatalog () =
        use stream =
            typeof<SafetyReport>.Assembly.GetManifestResourceStream("FDull.approved-apis.json")
            |> FDull.Transport.External.required "BUILD003: embedded API policy is missing."

        use json = JsonDocument.Parse stream

        let entries =
            json.RootElement.EnumerateArray()
            |> Seq.map (fun item ->
                let keys = item.EnumerateObject() |> Seq.map (fun p -> p.Name) |> Set.ofSeq

                if keys <> set [ "Assembly"; "Signature" ] then
                    invalidOp "BUILD003: invalid API policy keys."

                let assembly =
                    item.GetProperty("Assembly").GetString()
                    |> FDull.Transport.External.required "policy.assembly"

                let signature =
                    item.GetProperty("Signature").GetString()
                    |> FDull.Transport.External.required "policy.signature"

                if String.IsNullOrWhiteSpace assembly || String.IsNullOrWhiteSpace signature then
                    invalidOp "BUILD003: unresolved API identity."

                assembly, signature)
            |> Seq.toList

        if entries.IsEmpty || (Set.ofList entries).Count <> entries.Length then
            invalidOp "BUILD003: empty or duplicate API catalog."

        Set.ofList entries

    let private apis = lazy (readCatalog ())

    /// Whether the catalog approves the exact signature in that assembly. The catalog names one version
    /// of FSharp.Core and one of System.Runtime; a compatible version of either reads the same entries.
    /// A capability identity in a policy stays exact.
    let approvedIdentity (assembly: string) (signature: string) =
        let named =
            if isCoreIdentity assembly then
                coreIdentity
            elif List.contains assembly compatibleRuntimeIdentities then
                runtimeIdentity
            else
                assembly

        Set.contains (named, signature) apis.Value

    let approvedApi (symbol: FSharpMemberOrFunctionOrValue) =
        approvedIdentity symbol.Assembly.QualifiedName symbol.XmlDocSig

    let validate () =
        SafetyRules.validate ()
        apis.Force() |> ignore

    let entityName (entity: FSharpEntity) =
        defaultArg entity.TryFullName entity.DisplayName

    let purePrimitiveTypes =
        set
            [ "System.String"
              "System.Boolean"
              "System.Char"
              "System.Byte"
              "System.SByte"
              "System.Int16"
              "System.UInt16"
              "System.Int32"
              "System.UInt32"
              "System.Int64"
              "System.UInt64"
              "System.Single"
              "System.Double"
              "System.Decimal"
              "System.DateTimeOffset"
              "System.DateTime"
              "System.TimeSpan"
              "System.Guid"
              "System.StringComparison"
              "Microsoft.FSharp.Core.Unit" ]

    let immutableContainers =
        set
            [ "Microsoft.FSharp.Collections.FSharpList`1"
              "Microsoft.FSharp.Collections.FSharpMap`2"
              "Microsoft.FSharp.Collections.FSharpSet`1"
              "Microsoft.FSharp.Core.FSharpOption`1"
              "Microsoft.FSharp.Core.FSharpValueOption`1"
              "Microsoft.FSharp.Core.FSharpResult`2" ]

    let attributes =
        set
            [ "Microsoft.FSharp.Core.RequireQualifiedAccessAttribute"
              "Microsoft.FSharp.Core.NoEqualityAttribute"
              "Microsoft.FSharp.Core.NoComparisonAttribute"
              "Microsoft.FSharp.Core.StructuralEqualityAttribute"
              "Microsoft.FSharp.Core.StructuralComparisonAttribute" ]

    let format (diagnostic: SafetyDiagnostic) =
        $"%s{diagnostic.File}(%d{diagnostic.StartLine},%d{diagnostic.StartColumn}): error %s{diagnostic.Rule}: %s{diagnostic.Message} %s{diagnostic.Alternative} [%s{diagnostic.Profile}; %s{diagnostic.Policy}]"

    let toJson report =
        JsonSerializer.Serialize(report, JsonSerializerOptions(WriteIndented = true))

    let toSarifWithExclusions (exclusions: (string * string) list) (report: SafetyReport) =
        JsonSerializer.Serialize(
            {| version = "2.1.0"
               ``$schema`` = "https://json.schemastore.org/sarif-2.1.0.json"
               runs =
                [ {| tool = {| driver = {| name = "FDull"; version = version |} |}
                     properties =
                      {| excludedProjects =
                          exclusions
                          |> List.map (fun (file, reason) -> {| file = file; reason = reason |}) |}
                     invocations =
                      [ {| executionSuccessful = report.Complete
                           exitCode = report.ExitCode |} ]
                     results =
                      report.Diagnostics
                      |> List.map (fun d ->
                          {| ruleId = d.Rule
                             level = "error"
                             message = {| text = d.Message + " " + d.Alternative |}
                             locations =
                              [ {| physicalLocation =
                                    {| artifactLocation = {| uri = Uri(Path.GetFullPath d.File).AbsoluteUri |}
                                       region =
                                        {| startLine = max 1 d.StartLine
                                           startColumn = max 1 d.StartColumn
                                           endLine = max 1 d.EndLine
                                           endColumn = max 1 d.EndColumn |} |} |} ] |}) |} ] |},
            JsonSerializerOptions(WriteIndented = true)
        )

    let toSarif (report: SafetyReport) = toSarifWithExclusions [] report
