using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using AwesomeAssertions;

namespace OrcaCore.DeveloperSurface.Guards;

[Trait(GuardTraits.Phase, GuardTraits.Phase0)]
[Trait(GuardTraits.Disposition, GuardTraits.Infrastructure)]
public sealed partial class OpenSpecCorpusGuards
{
    private const string OpenTaskState = "Open";
    private const string CompleteTaskState = "Complete";
    private const string ProposedPostGateStage = "Proposed";
    private const string ApprovedPendingPostGateStage = "ApprovedPending";
    private const string CompletePostGateStage = "Complete";
    private const string DagFriendCloseoutArtifact =
        "openspec/changes/admit-dag-authoring-friend-boundary/artifacts/" +
        "task-3-2-authoring-friend-closeout-2026-09-29.md";
    private const string DagFriendCloseoutArtifactSha256 =
        "00c1fd7e1e3add9531cd1dc46d8103f023825ef6965a1a7482cf8e435671385c";
    private static readonly PostGateProposedSuccessor[] ExactProposedDagSuccessors =
    [
        new(
            "admit-dag-authoring-friend-boundary",
            "reshape-developer-facing-interfaces",
            "developer-facing-surface",
            "Implementation package boundaries use exact internal friends",
            "ADDED",
            "MODIFIED",
            ProposedPostGateStage,
            "1.3"),
        new(
            "admit-dag-authoring-friend-boundary",
            "reshape-developer-facing-interfaces",
            "repository-foundation",
            "Dependency direction remains one-way",
            "MODIFIED",
            "MODIFIED",
            ProposedPostGateStage,
            "1.3")
    ];
    private static readonly PostGateApprovedPendingSuccessor[] ExactApprovedPendingDagSuccessors =
    [
        new(
            "developer-facing-surface",
            "Implementation package boundaries use exact internal friends",
            ApprovedPendingPostGateStage,
            "e12c77e5d3a8eaf30dbe31a68ffe4baec3b105023dd5f1512d3f062917a312d0",
            "bed102a2e4c98598b30cbb741c956a236f2050d27d88e6fc567b915f5b260793"),
        new(
            "repository-foundation",
            "Dependency direction remains one-way",
            ApprovedPendingPostGateStage,
            "d0d512ea59ea8da595770b5437d7faa7565773c6cd8845850d2dea6010b54b29",
            "bbae0c226c6824570650d1f6f980e3b74e6c35cb196784581eef20e6e3563ce9")
    ];
    private static readonly PostGateApprovedPendingEvidence ExactDagFriendApprovalEvidence = new(
        ApprovedPendingPostGateStage,
        "89a2b475ebaeed82de2fd2edaf1f31b371bd71a4",
        "bbac0977bffce25881a7f27f48b075cda7dc206f",
        "docs/review/developer-facing-interface-section-08-task-8-2-dag-friend-contract-yyy-1-remediation-independent-review-verdict-2026-09-27.md",
        "398031734b5b98d3244e19e85f519c464aae80f2faf843e0c34d3b0c180cdf2f",
        "1.2",
        "1.3",
        "1.4",
        "2.1");
    private static readonly PostGateCompleteEvidence ExactDagFriendCompleteEvidence = new(
        CompletePostGateStage,
        "a9f835f939d683500ca231c7ba491ab8eae2aaae",
        "cf11b3f6732f11250ba3a0255114bcdc4ae00060",
        "055e7b8e71e8dfe79e76f267f8782b7f6f79f7b8",
        "docs/review/developer-facing-interface-section-08-task-8-2-dag-authoring-source-zzz-remediation-independent-review-verdict-2026-09-28.md",
        "513871b82c87f5949d4801108f4f1c901b8f8cfe7084121217359cf96a9ccd4a",
        "docs/review/developer-facing-interface-section-08-task-8-2-dag-authoring-source-zzz-remediation-dirty-manifest-2026-09-28.txt",
        "c9462505515394deb34865b8fd9e5c4dd94c6427733498c89cae586f98ec020a",
        "docs/review/developer-facing-interface-section-08-task-8-2-dag-authoring-source-zzz-remediation-independent-review-request-2026-09-28.md",
        "c2e58b564b92bacd8ab32ee9f6ada943a0ffb28bbbcdf1fd8a9e837805b444bf",
        5,
        ["2.1", "2.2", "2.3", "2.4", "2.5"],
        [
            "tests/OrcaCore.DeveloperSurface.Guards/DagInternalMemberReferenceGuards.cs",
            "tests/OrcaCore.DeveloperSurface.Guards/DagAuthoringBehaviorGuards.cs",
            "tests/OrcaCore.Core.Tests/Compilation/PublicDefinitionCompilerContractTests.cs"
        ]);
    private static readonly PostGateCompleteEvidence ExactRuntimeViewCompleteEvidence = new(
        CompletePostGateStage,
        "4eb2e8d3a68e0ae7d873bd4f54c53735beefb132",
        "bd378abbadc5ba6989831814be1e67db0c9dcfa9",
        "2fdfa59a747a5d1d1667abd63a8def88168a172b",
        "docs/review/developer-facing-interface-section-08-task-8-3-runtime-view-source-independent-review-verdict-2026-10-04.md",
        "b8c6c1da867c940e04330a0725993a77355eef29ae3a54717dc58297fb2740ce",
        "docs/review/developer-facing-interface-section-08-task-8-3-runtime-view-source-dirty-manifest-2026-10-04.txt",
        "6d92fc3d518644f6c3f767302a027c09767a28064e442402ffae7a213e5583e0",
        "docs/review/developer-facing-interface-section-08-task-8-3-runtime-view-source-independent-review-request-2026-10-04.md",
        "0404fcb6d789800df2f19feb1e57afca351411548db8e6a65749a6a944bcd3d2",
        4,
        ["2.1", "2.2", "2.3", "2.4"],
        [
            "tests/OrcaCore.DeveloperSurface.Guards/DagRuntimeViewBoundaryGuards.cs",
            "tests/OrcaCore.DeveloperSurface.Guards/Fixtures/dag-runtime-view-behavior.cs.txt",
            "src/OrcaCore.Dag.Hosting/DagInputMappingAdapter.cs"
        ]);
    private const string RuntimeViewSourceActivationCommit = "1d8941b7c4e4a96752b33684075d152494057c49";
    private const string DurableDagChildContractArtifact = "openspec/changes/reshape-developer-facing-interfaces/artifacts/task-8-4-durable-dag-bridge-contract-br-remediation-2026-10-04.md";
    private const string DurableDagChildContractSha256 = "6be4d3d9dfcb52078a518713819420b84ea7dbd02aef49ceb0506a6f081d06ce";
    private const string RejectedDurableDagChildContractArtifact = "openspec/changes/reshape-developer-facing-interfaces/artifacts/task-8-4-durable-dag-bridge-contract-2026-10-04.md";
    private const string RejectedDurableDagChildContractSha256 = "acbb4b7030cc1c7e2c7d5c48d7d9830dcebe21e362cbc60092db41cc59075b50";
    private const string RuntimeViewCloseoutArtifact = "openspec/changes/admit-dag-hosting-runtime-view/artifacts/task-3-2-runtime-view-closeout-2026-10-04.md";
    private const string RuntimeViewCloseoutSha256 = "8a2eb6b3e860fb45031fb55115911570d2478a26e7fad5aaeb12d24188753a9d";
    private const string DagFacadeSeamChange = "admit-dag-public-handle-seam";
    private static readonly PostGateDagFacadeCompleteEvidence ExactDagFacadeCompleteEvidence = new(
        CompletePostGateStage, DagFacadeApprovedHistory.Implementation, DagFacadeApprovedHistory.ImplementationEvidence,
        DagFacadeApprovedHistory.Merge, DagFacadeApprovedHistory.MergeEvidence,
        "openspec/changes/admit-dag-public-handle-seam/artifacts/task-3-2-owner-authority-2026-11-16.md",
        "5ebb2522aa95ee2a38e240991ba3299e2075391551806754a8672772abf41655");
    private static readonly PostGateProposedRunSuccessor[] ExactProposedDagFacadeSeamSuccessors =
    [
        new("developer-facing-surface", "Implementation package boundaries use exact internal friends", DagFacadeSeamChange,
            "admit-dag-hosting-runtime-view", "MODIFIED", "MODIFIED", CompletePostGateStage, "1.3",
            "3a848931f75b44c6cf2edf97b564c6e213b23d90720701a31a4a45394cbf93ab",
            "a55739a1ab663d7d5f3671d7c0bf1360273f708be9871c8d001fe9a861de02f0"),
        new("repository-foundation", "Dependency direction remains one-way", DagFacadeSeamChange,
            "admit-dag-hosting-runtime-view", "MODIFIED", "MODIFIED", CompletePostGateStage, "1.3",
            "f0dbc156d044536a83d73934dfcb6eaac5f974069b1a5c555433f2a4b56a1ab8",
            "96d1b6248ced6c4e5682d980b108abdca86de0d82961310ec06a63f9d4b89892"),
        new("developer-facing-surface", "Completion waits are notification-driven and race-free", DagFacadeSeamChange,
            "expose-ephemeral-failures-and-settlement", "MODIFIED", "MODIFIED", CompletePostGateStage, "1.3",
            "75d08ccdd5fec3e6eff08fed12972548212774fcce684af3f91b9de45a6833c1",
            "14f49ff22a1fb51f913ce431dadb15d9f77557fdb30cfdce5dfa4c9d6791b07a"),
        new("management-and-querying", "DAG terminal waiting is notification-driven", DagFacadeSeamChange,
            "reshape-developer-facing-interfaces", "ADDED", "MODIFIED", CompletePostGateStage, "1.3",
            "0e00b3bc7ae11980a67c0f5878577473c8e237e66c9769c2ad9b7425b547924e",
            "02fb7fe339c68c23604c07aeede15d7e6ba1791425bc2d138abae582525c642e"),
        new("developer-facing-surface", "Closed registration and start results retain a cast-free success path", DagFacadeSeamChange,
            "reshape-developer-facing-interfaces", "ADDED", "MODIFIED", CompletePostGateStage, "1.3",
            "5afa82ae478b50c595c572d9fb99157e4e76105606847d35ad402b09f3d3441e",
            "d14accd6a3fdfe38f6f6bfdffa60783aeb1e7ef9492850a7cc5340676295ffce")
    ];

    private const string DagRunChange = "admit-durable-dag-run-progression";
    private const string DagRunTasks = "openspec/changes/admit-durable-dag-run-progression/tasks.md";
    private const string DagSourceCloseoutArtifact =
        "openspec/changes/admit-durable-dag-run-progression/artifacts/task-2-1-2-3-source-closeout.md";
    private const string DagSourceCloseoutLink =
        " [Compiled source closeout and qualification status](artifacts/task-2-1-2-3-source-closeout.md).";
    private static readonly string[] DagSourceCloseoutTasks = ["2.1", "2.2", "2.3"];
    private const string DagRunQualificationArtifact =
        "openspec/changes/admit-durable-dag-run-progression/artifacts/task-3-1-final-qualification.md";
    private const string DagRunQualificationLink =
        " [Final qualification evidence](artifacts/task-3-1-final-qualification.md).";
    private const string DagRunRegistryPath =
        "tests/OrcaCore.DeveloperSurface.Guards/Fixtures/post-gate-amendment-path.json";
    private const string DagRunFinalTaskText =
        "3.2 Obtain independent final APPROVE, bind Complete to actual checkpoint/evidence/verdict objects, " +
        "checkpoint the closeout, add its evidence, then activate this checkbox only. Archive separately if requested.";
    private const string DagRunRegistryVerdictPath =
        "docs/review/durable-dag-progression-task-3-2-review-2026-12-03.md";
    private static readonly PostGateDagRunCompleteEvidence ExactDagRunCompleteEvidence = new(
        "71d93232d80e35e03ce79bf7a7b88abbe7fb80eb",
        "73d4908871159e9ea7ad4d0091e30c92eb78dcc8",
        "d85e04010729379aadce2b5a51b3f6cf813cbba2",
        "docs/review/durable-dag-progression-task-3-1-review-2026-12-03.md",
        "a7c6915d26b9ae8a5b9f9f8085e2133883c3724989840aa31d515e126d164326");
    private const string DagBridgeCloseoutArtifact =
        "openspec/changes/reshape-developer-facing-interfaces/artifacts/task-8-4-8-5-compiled-closeout.md";
    private const string DagBridgeCloseoutLink =
        " [Compiled child protocol and progression evidence](artifacts/task-8-4-8-5-compiled-closeout.md).";
    private static readonly (string Path, string Sha256)[] RejectedDagRunContractArtifactPins =
    [
        ("openspec/changes/admit-durable-dag-run-progression/artifacts/task-1-1-run-contract-2026-10-04.md", "a792b9d44968612d852fe772e1b7195c4880291530895aa082453fde23729d7b"),
        ("openspec/changes/admit-durable-dag-run-progression/artifacts/task-1-1-exact-api-additions-2026-10-04.md", "61afd2af3b2e6a633bdafc113080de518195970d34e084815537784ddff7e0f8"),
        ("openspec/changes/admit-durable-dag-run-progression/artifacts/task-1-1-standalone-signatures-2026-10-04.cs", "5dab933db0b6f4aff8903e26f8f535ebd1478a6f66866e916e699cfe57277c75"),
        ("openspec/changes/admit-durable-dag-run-progression/artifacts/task-1-1-run-contract-rc-1-remediation-2026-10-04.md", "24fa34f3957bbfe8c288dc74163562d4b808763193f114e48fc2e8bc78009ac9"),
        ("openspec/changes/admit-durable-dag-run-progression/artifacts/task-1-1-exact-api-additions-rc-1-remediation-2026-10-04.md", "3b776f5884681a02313372589c85b237e3e053590b1081c295be669cb7ef30e0"),
        ("openspec/changes/admit-durable-dag-run-progression/artifacts/task-1-1-standalone-signatures-rc-1-remediation-2026-10-04.cs", "f655afc1b72e1c3d2af7d56ed23d72581d73d8b8b5c97586e4c695abb3d25918"),
        ("openspec/changes/admit-durable-dag-run-progression/artifacts/task-1-1-rc-1-review-remediation-2026-10-04.md", "12e166d5e3177a530b04715af91aac36cd81ebff9aaedd98d967396c9e87d014"),
        ("openspec/changes/admit-durable-dag-run-progression/artifacts/task-1-1-run-contract-rc-2-remediation-2026-10-05.md", "4cab5d4e8a6385505e6875e26767d92b728b740f98d2a70a489989f48552ec2b"),
        ("openspec/changes/admit-durable-dag-run-progression/artifacts/task-1-1-exact-api-additions-rc-2-remediation-2026-10-05.md", "a11d2c44ce97baa62840545732d412b2d81710f39f56be39a8c892791eee9aeb"),
        ("openspec/changes/admit-durable-dag-run-progression/artifacts/task-1-1-standalone-signatures-rc-2-remediation-2026-10-05.cs", "8301094ba0a14634f9c8ba08ac2642eb2b8e5128981da453ecd0623762926189"),
        ("openspec/changes/admit-durable-dag-run-progression/artifacts/task-1-1-rc-2-review-remediation-2026-10-05.md", "bb9269d9b489de36a3fb4d4dbfb4a1533e93d11a7cc725b9ad28e451d438a5c3")
    ];
    private static readonly (string Path, string Sha256)[] DagRunContractPlanningPins =
    [
        ("openspec/changes/admit-durable-dag-run-progression/proposal.md", "7a7171de1ed81cfb9afd08dcb88f74c9de99dd8bf888169a346dc94ec2af4d11"),
        ("openspec/changes/admit-durable-dag-run-progression/design.md", "f63cbe461c6205a8f75e25a8fc16c1fc4a55e5b3782164baf7f2beea3a79fa9c"),
        (DagRunTasks, "96f3ea32fce421f41d82bfa86361d9465e016176f41cf8684efbe55c6b157e9d"),
        ("openspec/changes/admit-durable-dag-run-progression/artifacts/task-1-1-run-contract-rc-3-remediation-2026-10-05.md", "f8a1a7f6d69dc337854dd7e6dc9bbe59a2e7c3a43329635cf1b57c9f8280d665"),
        ("openspec/changes/admit-durable-dag-run-progression/artifacts/task-1-1-exact-api-additions-rc-3-remediation-2026-10-05.md", "766ad5d84c90a0666a8a631018fdd686f9a59b00d6c8d50f3378b1b4fa6a308f"),
        ("openspec/changes/admit-durable-dag-run-progression/artifacts/task-1-1-standalone-signatures-rc-3-remediation-2026-10-05.cs", "8301094ba0a14634f9c8ba08ac2642eb2b8e5128981da453ecd0623762926189"),
        ("openspec/changes/admit-durable-dag-run-progression/artifacts/task-1-1-rc-3-review-remediation-2026-10-05.md", "6854085ef46e37b3fc699df3e5dc592618dac640518f3fffbdb80b858b3a9418"),
        ("openspec/changes/admit-durable-dag-run-progression/artifacts/task-1-3-1-4-rc-3-transition-addendum-2026-10-05.md", "cff6f3a4b89e69dca3509785cc8eab4830aa2a43c89b9a0930b23c9a3afcd0ea"),
        ("openspec/changes/admit-durable-dag-run-progression/artifacts/task-2-1-stream-identity-slice-2026-10-07.md", "64e20cbd84d5d00876ee762a981745f14ba5699bbfdbbee34c18db6793ed420d"),
        ("openspec/changes/admit-durable-dag-run-progression/artifacts/task-2-4-3-1-source-evidence-closeout-2026-11-15.md", "80969ba6558643cb880251f4b3adb049a2386044f6b78fa6f69b5ae0f141780b")
    ];
    private static readonly (string Path, string Sha256)[] DagRunDocumentDispositionPins =
    [
        ("CLAUDE.md", "3a899dfecf99a7fe3a12cb76b10a2bfafd07bea5947e09ce8a32f478e5092fe7"),
        ("docs/specs/03-domain-model-and-glossary.md", "45cb3a43f1a755118c3e18b55ee1d7e8ed519d5cf166d2cca24dc76cb3879adb"),
        ("docs/specs/04-requirements-core-runtime.md", "ef4f53846c69a29ad60d7f51ee7bb04ebec92c33af1d0be51151d2c05d8ef0bc"),
        ("docs/specs/05-requirements-events-waits-timers.md", "f1ea64fd27156d81d5f37c3759c3af2ca6616c4b7b1f05c10d0567fe6913da95"),
        ("docs/specs/06-requirements-durable-execution.md", "45f9650c2d5f74654e03733728483cc3e7477d13eba820df0b4b3204303013db"),
        ("docs/specs/08-requirements-composition.md", "84ad0a558bc902e51380ccd47694bd6be80068c3ba485173f8e5cdcf2e17c4ae"),
        ("docs/specs/10-provider-model-and-extensibility.md", "9b2c9f34061ae82b2cd52cbfbd1b59867a54c8a91fbe2cbd1026ec440f044bf5"),
        ("docs/specs/12-acceptance-criteria.md", "5400b099abf38d2188663b7e713eb60f906b0dc08e38dba46881c4e88782196a"),
        ("docs/specs/16-requirements-durable-driver.md", "67c40b3abe4bf3ce6fa3ee307287bb8a01b4f6794f873d24a00aa1d21d39a413"),
        ("docs/specs/17-selected-mode-capability-matrix.md", "53eadff080b2b04c70897d7cdaec2ccda012c107fba6c53fd353447314ce8b17"),
        ("docs/implementation/00-stack-decisions.md", "7411580f55b0c6195b5fc94f4ce88a56680d0171d5cdb7c6ea98263188907767"),
        ("docs/implementation/01-solution-architecture.md", "7f66897ee805d202262efffc519c83ae75c031e78eeeed27c74a693799ce0464"),
        ("docs/implementation/developer-facing-interface-refactor-phased-plan-2026-07-14.md", "2341d850171fd2543bc6162cb8c10a1508908be1a2e31cd2f0652777a30377b3"),
        ("docs/implementation/README.md", "9d085edf18528253b7c582288de4f82a66d2c2091effd9c02abe4c720eb15dd1"),
        ("docs/project-technical-overview.md", "682cfba06461fc2c3727ab79a9b4775e8d00adb62585384dacdb2812b2b704d7"),
        ("docs/durable-driver-lane-host.md", "9ba3d56b50b3946fb50451fba83ffb5afa253013aa95b22f1ff092880a3ab989")
    ];

    private static readonly PostGateProposedRunSuccessor[] ExactProposedDagRunSuccessors =
    [
        new("durable-persistence-and-outbox", "Workflow store persists first-class durable records", DagRunChange,
            "reshape-developer-facing-interfaces", "MODIFIED", "MODIFIED", ProposedPostGateStage, "1.3",
            "75cf33d00e6129e0ae702d04a37e0438358158adb76101bf9896dcc8144b6020",
            "7d0fd8f4345f412fc3b76b82e5bbbe76dc420b2d43fcff99bc927f12fb7e9660"),
        new("durable-persistence-and-outbox", "Outbox delivery is adapter-driven and at-least-once", DagRunChange,
            "reshape-developer-facing-interfaces", "MODIFIED", "MODIFIED", ProposedPostGateStage, "1.3",
            "777a930986599b2931d71b6b3665e15fadf5869d4df748b954bf6f252670551d",
            "2aa07f46a0a53766db5aaf3adc743506e615f542d2bf6e9c033fbaa0db34f926"),
        new("durable-persistence-and-outbox", "First-release provider ownership and schemas are exact", DagRunChange,
            "reshape-developer-facing-interfaces", "ADDED", "MODIFIED", ProposedPostGateStage, "1.3",
            "1b539ab44adefc0cd020131c389ff420b6c31b2973cd123bd7e59ed436e852cb",
            "30ffcff973c7aac408396c002180b75d995b60493163b8f62ba0455df73260db"),
        new("durable-runtime", "Durable DAG progression is runtime owned", DagRunChange,
            "reshape-developer-facing-interfaces", "ADDED", "MODIFIED", ProposedPostGateStage, "1.3",
            "11741edaf2f26fd43846948d5395a8fe5be92ce61c016e3dc232d11dc810cd40",
            "fe738cf91b0a4048a9594deac8650a86c70d0bd9b35d2394d9be8b217e61dac8")
    ];

    private static readonly PostGateApprovedRunSuccessor[] ExactApprovedDagRunSuccessors =
    [
        new("durable-persistence-and-outbox", "Workflow store persists first-class durable records", DagRunChange,
            "reshape-developer-facing-interfaces", "MODIFIED", "MODIFIED", ApprovedPendingPostGateStage, "1.3",
            "75cf33d00e6129e0ae702d04a37e0438358158adb76101bf9896dcc8144b6020", "7d0fd8f4345f412fc3b76b82e5bbbe76dc420b2d43fcff99bc927f12fb7e9660", "7d0fd8f4345f412fc3b76b82e5bbbe76dc420b2d43fcff99bc927f12fb7e9660"),
        new("durable-persistence-and-outbox", "Outbox delivery is adapter-driven and at-least-once", DagRunChange,
            "reshape-developer-facing-interfaces", "MODIFIED", "MODIFIED", ApprovedPendingPostGateStage, "1.3",
            "777a930986599b2931d71b6b3665e15fadf5869d4df748b954bf6f252670551d", "2aa07f46a0a53766db5aaf3adc743506e615f542d2bf6e9c033fbaa0db34f926", "2aa07f46a0a53766db5aaf3adc743506e615f542d2bf6e9c033fbaa0db34f926"),
        new("durable-persistence-and-outbox", "First-release provider ownership and schemas are exact", DagRunChange,
            "reshape-developer-facing-interfaces", "ADDED", "MODIFIED", ApprovedPendingPostGateStage, "1.3",
            "1b539ab44adefc0cd020131c389ff420b6c31b2973cd123bd7e59ed436e852cb", "30ffcff973c7aac408396c002180b75d995b60493163b8f62ba0455df73260db", "30ffcff973c7aac408396c002180b75d995b60493163b8f62ba0455df73260db"),
        new("durable-runtime", "Durable DAG progression is runtime owned", DagRunChange,
            "reshape-developer-facing-interfaces", "ADDED", "MODIFIED", ApprovedPendingPostGateStage, "1.3",
            "11741edaf2f26fd43846948d5395a8fe5be92ce61c016e3dc232d11dc810cd40", "fe738cf91b0a4048a9594deac8650a86c70d0bd9b35d2394d9be8b217e61dac8", "81fe1db4624403098328534bb4903b4bf8df5c99d382783ce567077414a83904")
    ];
    private static readonly PostGateApprovedRunSuccessor[] ExactCompleteDagRunSuccessors =
        ExactApprovedDagRunSuccessors.Select(row => row with { Stage = CompletePostGateStage }).ToArray();
    private static readonly PostGateSupersededPredecessor[] ExactDagRunSupersededPredecessors =
    [
        new("reshape-developer-facing-interfaces", "durable-persistence-and-outbox", "Workflow store persists first-class durable records", "MODIFIED",
            "75cf33d00e6129e0ae702d04a37e0438358158adb76101bf9896dcc8144b6020", "7d0fd8f4345f412fc3b76b82e5bbbe76dc420b2d43fcff99bc927f12fb7e9660"),
        new("reshape-developer-facing-interfaces", "durable-persistence-and-outbox", "Outbox delivery is adapter-driven and at-least-once", "MODIFIED",
            "777a930986599b2931d71b6b3665e15fadf5869d4df748b954bf6f252670551d", "2aa07f46a0a53766db5aaf3adc743506e615f542d2bf6e9c033fbaa0db34f926"),
        new("reshape-developer-facing-interfaces", "durable-persistence-and-outbox", "First-release provider ownership and schemas are exact", "ADDED",
            "1b539ab44adefc0cd020131c389ff420b6c31b2973cd123bd7e59ed436e852cb", "30ffcff973c7aac408396c002180b75d995b60493163b8f62ba0455df73260db"),
        new("reshape-developer-facing-interfaces", "durable-runtime", "Durable DAG progression is runtime owned", "ADDED",
            "11741edaf2f26fd43846948d5395a8fe5be92ce61c016e3dc232d11dc810cd40", "81fe1db4624403098328534bb4903b4bf8df5c99d382783ce567077414a83904")
    ];
    private static readonly PostGateRunApprovalEvidence ExactDagRunApprovalEvidence = new(
        ApprovedPendingPostGateStage, "e6802a348b0180d5eaad3be99b32e3204c5c25a1", "d367ced646461fb78c8c85dea5bf1fb142e640f7",
        "578593efd3709a5e9a14582d572eb4275324de3e",
        "docs/review/developer-facing-interface-section-08-task-8-4-dag-run-contract-rc-3-remediation-independent-review-verdict-2026-10-05.md",
        "b7c9d54dcfdbcc8fd3ec2ef99c43fb313e9b400a038b6da7f13b969b2feead4c", "1.3", "1.4",
        "artifacts/task-1-3-1-4-rc-3-transition-addendum-2026-10-05.md", "cff6f3a4b89e69dca3509785cc8eab4830aa2a43c89b9a0930b23c9a3afcd0ea",
        "SeparateReviewedRegistryDisposition", "SeparateReviewedMoveAndProvenanceRefreeze");

    private const string RuntimeViewChange = "admit-dag-hosting-runtime-view";
    private static readonly PostGateRuntimeViewSuccessor[] ExactProposedRuntimeViewSuccessors =
    [
        new("developer-facing-surface", "Implementation package boundaries use exact internal friends",
            RuntimeViewChange, "admit-dag-authoring-friend-boundary", "MODIFIED", "MODIFIED",
            ProposedPostGateStage, "1.3",
            "bed102a2e4c98598b30cbb741c956a236f2050d27d88e6fc567b915f5b260793",
            "3a848931f75b44c6cf2edf97b564c6e213b23d90720701a31a4a45394cbf93ab"),
        new("repository-foundation", "Dependency direction remains one-way",
            RuntimeViewChange, "admit-dag-authoring-friend-boundary", "MODIFIED", "MODIFIED",
            ProposedPostGateStage, "1.3",
            "bbae0c226c6824570650d1f6f980e3b74e6c35cb196784581eef20e6e3563ce9",
            "f0dbc156d044536a83d73934dfcb6eaac5f974069b1a5c555433f2a4b56a1ab8")
    ];
    private static readonly PostGateApprovedPendingSuccessor[] ExactApprovedRuntimeViewSuccessors =
    [
        new("developer-facing-surface", "Implementation package boundaries use exact internal friends", ApprovedPendingPostGateStage,
            "bed102a2e4c98598b30cbb741c956a236f2050d27d88e6fc567b915f5b260793", "3a848931f75b44c6cf2edf97b564c6e213b23d90720701a31a4a45394cbf93ab"),
        new("repository-foundation", "Dependency direction remains one-way", ApprovedPendingPostGateStage,
            "bbae0c226c6824570650d1f6f980e3b74e6c35cb196784581eef20e6e3563ce9", "f0dbc156d044536a83d73934dfcb6eaac5f974069b1a5c555433f2a4b56a1ab8")
    ];
    private static readonly PostGateSupersededPredecessor[] ExactRuntimeViewSupersededPredecessors =
    [
        new("reshape-developer-facing-interfaces", "developer-facing-surface", "Implementation package boundaries use exact internal friends", "ADDED",
            "e12c77e5d3a8eaf30dbe31a68ffe4baec3b105023dd5f1512d3f062917a312d0", "3a848931f75b44c6cf2edf97b564c6e213b23d90720701a31a4a45394cbf93ab"),
        new("admit-dag-authoring-friend-boundary", "developer-facing-surface", "Implementation package boundaries use exact internal friends", "MODIFIED",
            "bed102a2e4c98598b30cbb741c956a236f2050d27d88e6fc567b915f5b260793", "3a848931f75b44c6cf2edf97b564c6e213b23d90720701a31a4a45394cbf93ab"),
        new("reshape-developer-facing-interfaces", "repository-foundation", "Dependency direction remains one-way", "MODIFIED",
            "d0d512ea59ea8da595770b5437d7faa7565773c6cd8845850d2dea6010b54b29", "f0dbc156d044536a83d73934dfcb6eaac5f974069b1a5c555433f2a4b56a1ab8"),
        new("admit-dag-authoring-friend-boundary", "repository-foundation", "Dependency direction remains one-way", "MODIFIED",
            "bbae0c226c6824570650d1f6f980e3b74e6c35cb196784581eef20e6e3563ce9", "f0dbc156d044536a83d73934dfcb6eaac5f974069b1a5c555433f2a4b56a1ab8")
    ];
    private static readonly PostGateApprovedPendingEvidence ExactRuntimeViewApprovalEvidence = new(
        ApprovedPendingPostGateStage,
        "43d869fc29e7daa3ec567d4602960f458eb98492",
        "1ea7f44b5a32d058e04b913f387317c21747add5",
        "docs/review/developer-facing-interface-section-08-task-8-3-runtime-view-contract-rv-remediation-independent-review-verdict-2026-10-02.md",
        "5ff6b3322d3071149fefe583fd74fba35afa5d28ea6a81ca50637bcdb029b457",
        "1.2", "1.3", "1.4", "2.1");
    private const string RuntimeViewAtomicTransitionArtifact =
        "openspec/changes/admit-dag-hosting-runtime-view/artifacts/task-1-3-1-4-atomic-runtime-view-transition-2026-10-03.md";
    private const string RuntimeViewAtomicTransitionSha256 = "a2a261de206ec8ca6e54509d467431cb20b688d2bb2540520b42fc7a40ae1b9d";
    private static readonly PostGateHistoricalArtifact[] ExactHistoricalRuntimeViewContracts =
    [
        new(RuntimeViewChange, "artifacts/task-1-1-runtime-view-contract-2026-10-02.md", "5527189563e0f39eccbb9e56bc902d2e1e4cc9e2695e0db929cc5e4b03a7dc12"),
        new(RuntimeViewChange, "artifacts/task-1-1-runtime-view-contract-rv-remediation-2026-10-02.md", "2dec007df0e06740373fdc4c4d0cd69066d0d08cda417f141a3897a4b3824398")
    ];
    private const string RuntimeViewContractArtifact =
        "openspec/changes/admit-dag-hosting-runtime-view/artifacts/task-1-1-runtime-view-contract-rv-remediation-2026-10-02.md";
    private const string RuntimeViewContractArtifactSha256 =
        "2dec007df0e06740373fdc4c4d0cd69066d0d08cda417f141a3897a4b3824398";
    private const string RuntimeViewSignatureContractSha256 =
        "93e6490d8c132784600c3c9a59f8d27be2e22662236f6f5bf0ea12d0dd21dda9";
    private const string RuntimeViewNumberedProposalSha256 =
        "01ddf5443705b7bd6b8ea83fd4e9653a939aaaeaa7c5a476c5828bbe1e748b0c";
    private const string RuntimeViewNumberedBoundarySha256 =
        "ba63b470ebe4203987ee28e02d39295c2fc53a84ed2ac4e90c16c30649f83333";
    private const string RuntimeViewCompositionProposalSha256 =
        "979d6ee2b10543887ed0e2db26efc5f9d447e12555cb614878d4053e29337212";
    private const string RuntimeViewReshapeHandoffSha256 =
        "0b8672532ffd7574bd4f94694d4b4bf6cb6c5db3992298792139999e4d6b0cbf";
    private const string CurrentOpenSpecProvenanceSha256 =
        "d27a5e711c1ca002f5dd323d28fa6bbf5a61f470cc0a23dd9116234f04ba630f";
    private const string HistoricalCanonicalSourceCommit =
        "ba2478e995023b0712c44705174c2b0e3262f213";
    private const string HistoricalCanonicalRemovalCatalogSha256 =
        "81c06519ae95846b697df5e895e6bcbc9792c3e36afbe441529b3add15008ebd";
    private const int HistoricalCanonicalRemovalCatalogCount = 11;
    private const string ReviewManifestProvenanceFixture =
        "tests/OrcaCore.DeveloperSurface.Guards/Fixtures/review-manifest-provenance.json";
    private const string ReviewManifestCurrentMatchRefreshScript =
        "tests/OrcaCore.DeveloperSurface.Guards/refresh-review-manifest-current-matches.ps1";
    private const string Task81AuditArtifact =
        "openspec/changes/harmonize-downstream-capability-specs/artifacts/" +
        "task-8-1-final-harmonization-audit-2026-09-23.md";
    private const string Task81AuditSha256 =
        "0618ab997def24d79d58648f2adf29d65d619063cabfd4f279086d76a54a3a52";
    private const string FinalHarmonizationLedgerSectionSha256 =
        "03a52a610ab207696ca51458f37ac3b6568a1797b8562dfb9702b653a32d6ff1";
    private const string Task80RequirementGateArtifact =
        "openspec/changes/reshape-developer-facing-interfaces/artifacts/" +
        "task-8-0-section-8-requirement-gate-2026-09-26.md";
    private const string Task80RequirementGateSha256 =
        "52d0f179016832fb541ca52567a57eca23a22594830dbbc2a0f5708f0fff8543";
    private const string MissingApprovalReviewState = "MissingApproval";
    private const string RejectedReviewState = "Rejected";
    private const string ApprovalAwaitingEvidenceCommitReviewState =
        "ApprovalAwaitingEvidenceCommit";
    private const string ApprovedReviewState = "Approved";
    private const string OwnerAuthorizationAwaitingEvidenceCommitReviewState =
        "OwnerAuthorizationAwaitingEvidenceCommit";
    private const string OwnerAuthorizedReviewState = "OwnerAuthorized";
    private const string IndependentReviewAuthority = "IndependentReview";
    private const string OwnerAuthorizationAuthority = "OwnerAuthorization";
    private const string RetroactiveOwnerAuthorizationTask = "5.3";
    private const string ApprovalHistoryDecision =
        "When a later remediation round is also approved, every immutable approval remains registered and the " +
        "newest approval verdict governs the transition.";
    private const string SyntheticGitObjectId = "0123456789012345678901234567890123456789";
    private const string RetiredMaxActiveFibersName = "MaxActiveFibers";
    private const string DeliberatelyExcludedClaimsHeading = "## Deliberately excluded claims";
    private const string DeliberatelyExcludedClaimsSha256 =
        "a989ad5ea0773cdd22eb13b65194651b61035eef9da469369134921b730c56b1";
    private const string SemanticAppendixSourceSha256 =
        "131d22bea736b6c7c4ac8a310ef1db72c992dcc867776b664c01fe2988d57be6";
    private const string PublicAuthoringCompanionSha256 =
        "5be5b477db7b278581142c9e1ddea9318e0fc59ce4ca0c4eab772811fc5dd9a5";
    private const int SupersededOpenSpecProvenanceArtifactCatalogCount = 102;
    private const string SupersededOpenSpecProvenanceArtifactCatalogSha256 =
        "d4dd894e8f94b0baba488e4bed88b5f106e180dc395bcdf5a768dfff3b499109";
    private static readonly (string Path, string NormalizedSha256)[]
        SupersededOpenSpecProvenanceArtifacts =
        [
            ("openspec/changes/repair-durable-resume-metadata/artifacts/sync-openspec-provenance-2026-11-28.md",
                "0fc8ea1f38c764116e0bfa01242b843b9e64d8ed42474ff385108ed8ef95156c"),
            ("openspec/changes/repair-durable-resume-metadata/artifacts/master-integration-openspec-provenance-2026-11-28.md",
                "778fbeceda4604d8f326fa1792d4a46ff9182761595f1caf1d28ddba7c8e8dcf"),
            ("openspec/changes/add-ephemeral-host-shutdown/artifacts/contract-openspec-provenance-2026-10-18.md",
                "87f527a9a3cc39c6519fe75f860908778f705009fe23381e005104804f16c5e0"),
            ("openspec/changes/add-ephemeral-host-shutdown/artifacts/task-2-1-openspec-provenance-2026-10-19.md",
                "e7b975df3e0e42ba568c0ac4f1356def496701a1fd53e5a5808180eade642578"),
            ("openspec/changes/add-ephemeral-terminal-retention/artifacts/contract-r1-openspec-provenance-2026-10-16.md",
                "833de7f663e22f4faae4c6be66f1f4ca83cb392ed13834a4824957dac2e90ccf"),
            ("openspec/changes/add-ephemeral-terminal-retention/artifacts/task-2-1-openspec-provenance-2026-10-16.md",
                "8b4e385a0a79816e583b54b3bee269d11f2b3c0b14bbc7493246ac7d7d43c0bb"),
            ("openspec/changes/admit-dag-authoring-friend-boundary/artifacts/approved-pending-openspec-provenance-2026-09-27.md",
                "f174df2b0a8a352a0601eea879b7f3260fa49ab064451ad8da50c50550c9ff82"),
            ("openspec/changes/admit-dag-authoring-friend-boundary/artifacts/process-openspec-provenance-2026-09-27.md",
                "85cf55f19ce0b504e03d7f4deb038e993483b7d3ccfe547172d2e17cc673b7cf"),
            ("openspec/changes/admit-dag-hosting-runtime-view/artifacts/approved-pending-openspec-provenance-2026-10-03.md",
                "612d4b9e3ac08278c2e700139cad9780bb6d9d6230a240b9e57ba7627732969b"),
            ("openspec/changes/admit-dag-hosting-runtime-view/artifacts/contract-openspec-provenance-2026-10-02.md",
                "524053f5cf11e078aa2d6221c8105c51e040b9ba7cbcaedd85f3a9d90580e23e"),
            ("openspec/changes/admit-dag-hosting-runtime-view/artifacts/contract-rv-remediation-openspec-provenance-2026-10-02.md",
                "515a968b5027f8120b6a6ff4e87525542329fed42b6d5e6fa0eea8ad1f055125"),
            ("openspec/changes/admit-dag-hosting-runtime-view/artifacts/process-openspec-provenance-2026-09-30.md",
                "91c0cba8e867c03f41d8ec26c0aec7a194fdf36e5302b37d9541492ad58ae0c1"),
            ("openspec/changes/admit-dag-public-handle-seam/artifacts/implementation-candidate-openspec-provenance-2026-11-15.md",
                "253b87d542f75f07fa7ba9d32144b3b2935f07ccaac9b60a9aa6e1c9372b60bb"),
            ("openspec/changes/admit-dag-public-handle-seam/artifacts/integration-candidate-openspec-provenance-2026-11-16.md",
                "b274ab59f4ab98d16733b1c855d6e9cb4c069530e6c3e83df50eb8073ac710f4"),
            ("openspec/changes/admit-dag-public-handle-seam/artifacts/process-openspec-provenance-2026-11-15.md",
                "79b126a92190a24641047a83beba1fa255d3518355ab21b5041aa141feb776b7"),
            ("openspec/changes/admit-dag-public-handle-seam/artifacts/task-3-2-complete-openspec-provenance-2026-11-16.md",
                "536d2026616dab29647659128c22e1f817d2c419e1b860a48e5e4a566a2b5ad4"),
            ("openspec/changes/admit-durable-dag-run-progression/artifacts/approved-pending-openspec-provenance-2026-10-05.md",
                "7fef563b2d0e9ab2305052a4eacd04c669929270fe571c2bb3c27c653cbc4096"),
            ("openspec/changes/admit-durable-dag-run-progression/artifacts/contract-openspec-provenance-2026-10-04.md",
                "056ab2f1988260f2d7739e30840af1aabffffd8b27127cf308ae6d7f244b1a3a"),
            ("openspec/changes/admit-durable-dag-run-progression/artifacts/contract-rc-1-remediation-openspec-provenance-2026-10-04.md",
                "82221fa6f9c6a6008906016093f3896eb0302ebee04b64b241afdd4d2574c0e6"),
            ("openspec/changes/admit-durable-dag-run-progression/artifacts/contract-rc-2-remediation-openspec-provenance-2026-10-05.md",
                "ed72ca1557b8de8f288aa4f4daab827ec1805e80054b003efb13de4919e8abde"),
            ("openspec/changes/admit-durable-dag-run-progression/artifacts/contract-rc-3-remediation-openspec-provenance-2026-10-05.md",
                "bee1707d4f68bf2d00cc68e8d3ebfb1911d346379cbf533f5003c12b41ea4640"),
            ("openspec/changes/admit-durable-dag-run-progression/artifacts/process-openspec-provenance-2026-10-04.md",
                "e28513fa3f2f0f796dd31825f245f5494ba8a880f38e8bb79ab5dd8fc6d0896e"),
            ("openspec/changes/admit-durable-dag-run-progression/artifacts/task-2-1-stream-identity-openspec-provenance-2026-10-07.md",
                "f2739090a7644767e8de4cb3584d501f84a509b00fa9b2baf5007efc7bbf0333"),
            ("openspec/changes/archive/2026-11-23-verify-ephemeral-wait-ownership-with-tla/artifacts/archive-openspec-provenance-2026-11-23.md",
                "15057728f91b7fd4da00cdac7264652f699817c9403fb9897dba559f905748fc"),
            ("openspec/changes/archive/2026-11-23-verify-ephemeral-wait-ownership-with-tla/artifacts/merged-openspec-provenance-2026-11-23.md",
                "5a3a5188799639cf9f0d86be38ff9ac4a9bdf46521069a934553cfd59b058eb5"),
            ("openspec/changes/archive/2026-11-23-verify-ephemeral-wait-ownership-with-tla/artifacts/observation-merge-openspec-provenance-2026-11-23.md",
                "12001cd888b0a1fd51f37c50c05725a344ccf19e037a0e04b787d87780ddfc08"),
            ("openspec/changes/archive/2026-11-23-verify-ephemeral-wait-ownership-with-tla/artifacts/pilot-openspec-provenance-2026-11-17.md",
                "2997d9fe247ed66419a30d83ff10881de9aec4a7c5bfd8271961fa8941a989d9"),
            ("openspec/changes/assess-ephemeral-native-aot/artifacts/contract-openspec-provenance-2026-10-20.md",
                "492fb060d5046e7cd8b3cc088248fbef0eb631ed1110cd7ff6556f6383bd490a"),
            ("openspec/changes/assess-ephemeral-native-aot/artifacts/task-2-openspec-provenance-2026-10-21.md",
                "64b80c3defb2c055376dc3c03c02819e835a2b633e94f2b2006731e26858d12c"),
            ("openspec/changes/bound-runtime-observation/artifacts/proposed-openspec-provenance-2026-11-21.md",
                "49538952f6b9ee87424446625821bd0667ddc5f7e0c966787ea4014f5f178ba2"),
            ("openspec/changes/bound-runtime-observation/artifacts/sync-openspec-provenance-2026-11-21.md",
                "1de561cf48e0686e10ec22a598ff1c2f7b47b1b53ab276708431e72def47ccf6"),
            ("openspec/changes/clarify-ephemeral-start-shutdown/artifacts/process-openspec-provenance-2026-11-15.md",
                "db15cffd41fa1dabc47708e82223ac6f930fc2304f3895c44a0c25cf43a82cf5"),
            ("openspec/changes/clarify-ephemeral-start-shutdown/artifacts/sync-openspec-provenance-2026-11-15.md",
                "3d3fd01f1c547eb5addb117d3b653a4e506dc868290764c097cf5937d31fd043"),
            ("openspec/changes/enforce-lossless-workflow-values/artifacts/proposed-openspec-provenance-2026-11-17.md",
                "ec04c6ad8d874bd1c2320cdfa2d8d1b2456f96b375bdc4d7c94bd06976201091"),
            ("openspec/changes/enforce-lossless-workflow-values/artifacts/revised-proposed-openspec-provenance-2026-11-17.md",
                "c3f3ed9a5660e02a6eb0608041f03a20cb5d620270b3c1840e5854be8177bf21"),
            ("openspec/changes/enforce-lossless-workflow-values/artifacts/sync-openspec-provenance-2026-11-17.md",
                "851f5e377924c8fe05d70e98aea5d3944dddd017005ce985886f93134f21d1d3"),
            ("openspec/changes/expose-ephemeral-failures-and-settlement/artifacts/contract-openspec-provenance-2026-10-29.md",
                "9e654e3efc789b0b08cd6a00a7914cf12cfb487ab89381fa1149a302b443f28f"),
            ("openspec/changes/expose-ephemeral-failures-and-settlement/artifacts/task-2-1-openspec-provenance-2026-11-01.md",
                "af5312085b60e8e78207044909e3a794f73c96ce1da6de8dc3a9e3bbd62a5af5"),
            ("openspec/changes/grant-fifo-waiters-on-pool-upsize/artifacts/proposed-openspec-provenance-2026-11-23.md",
                "29a2392456bd07224c4b997623c107fe7cd0a09c2c9e77c5dd9b6531396e69c8"),
            ("openspec/changes/grant-fifo-waiters-on-pool-upsize/artifacts/sync-openspec-provenance-2026-11-23.md",
                "55733bbfd71dcd02e1ed87008a6a252028d827c784276079a50fabe36f782419"),
            ("openspec/changes/harmonize-downstream-capability-specs/artifacts/task-4-2-openspec-provenance-record-2026-08-18.md",
                "9e8709096f8f3efcb8ea1ee040d1ec6f13e997a320eb6fbb7f724ec708ae2958"),
            ("openspec/changes/harmonize-downstream-capability-specs/artifacts/task-6-6-openspec-provenance-refresh-2026-09-13.md",
                "01bbb6f1ed8e78b680e5bebc2157347ff80eed880e847a0375e1e9e9e2f65834"),
            ("openspec/changes/recover-latest-governance-state/artifacts/proposed-openspec-provenance-2026-11-23.md",
                "81ac3a3ea69d38df85549c0f8dfe9c83ad582f1b9a5d1dc206b1c844a866a8fe"),
            ("openspec/changes/recover-latest-governance-state/artifacts/sync-openspec-provenance-2026-11-23.md",
                "9d5fc496a3bf9133409cd14009fe05ef7d39da8494264a2342f7176270a22986"),
            ("openspec/changes/repair-ephemeral-continuation-commit-boundaries/artifacts/e06-openspec-provenance-2026-11-27.md",
                "a9d5ee132b2b0ca3f9ebae67dc7b81fc4ffd5ac186b6ec0aded51b4b8ce705a7"),
            ("openspec/changes/repair-ephemeral-continuation-commit-boundaries/artifacts/e08-integrated-openspec-provenance-2026-11-27.md",
                "5ee58f691456ed8880180ab71a292bed6556637dc462d1f1572eaaf4fc2b963d"),
            ("openspec/changes/repair-runtime-correctness/artifacts/proposed-openspec-provenance-2026-11-16.md",
                "64767fcef038d42e14ce53d153a6e6c5ffc4dd6434b12f4a166bddb0d8ac6acc"),
            ("openspec/changes/repair-runtime-correctness/artifacts/sync-openspec-provenance-2026-11-16.md",
                "bd1deb8b66871d3d785c9b07bb98a8eb6c999819082e99c1295dda78a76f05ab"),
            ("openspec/changes/retain-first-usable-dag-wake/artifacts/proposed-openspec-provenance-2026-11-27.md",
                "8f068d57fa53db9e52c006e1c6769348aa19a65dae2a7bd2eede8fdc7e5f46a1"),
            ("openspec/changes/retain-first-usable-dag-wake/artifacts/sync-openspec-provenance-2026-11-27.md",
                "fb3fadfd05a5a79d843330d350651ac739c1c0b14f9034d8e1b3e701e7f17c27"),
            ("openspec/changes/scope-sqlserver-provider-support/artifacts/merged-openspec-provenance-2026-11-27.md",
                "d3aaa6f9d0bcebc89607dda8eea5898403462fa589fa4c37a484b0277d45b55e"),
            ("openspec/changes/scope-sqlserver-provider-support/artifacts/proposed-openspec-provenance-2026-11-27.md",
                "b5c4c07345d25e28fe0cd5c61dbda17932682f7bde817fdb88ca1d4a6b3ae043"),
            ("openspec/changes/scope-sqlserver-provider-support/artifacts/sync-openspec-provenance-2026-11-27.md",
                "e3e224ed8a26c66858815f915085de8d0acebbc298811d45db419acdd77bb8fd"),
            ("openspec/changes/support-ephemeral-native-aot/artifacts/contract-openspec-provenance-2026-10-23.md",
                "3365cf351f0e6f5c6ddf7eb774e6ce9c531140001049f7465ebe092412da3e60"),
            ("openspec/changes/support-ephemeral-native-aot/artifacts/contract-r1-openspec-provenance-2026-10-23.md",
                "8e5dc4add42f31668db907b158bd79efbe1d8e170360f2a9c9c65be1300ac967"),
            ("openspec/changes/support-ephemeral-native-aot/artifacts/task-2-1-openspec-provenance-2026-10-24.md",
                "88f6c8b8440b522940eca7fdb61f8da2b244021de18a7d8056a4cf4741f912ef"),
            ("openspec/changes/support-ephemeral-native-aot/artifacts/task-2-2-openspec-provenance-2026-10-25.md",
                "d994e8d2f80644a864ffb085b3d52ef0fbc3b3b7153a61b1b5f2107aff2ea5e5"),
            ("openspec/changes/support-ephemeral-native-aot/artifacts/task-2-3-r1-openspec-provenance-2026-10-26.md",
                "17a708272839f1319d0cdcf2aeee6438d98d0855f6202038f5217275a0428c05"),
            ("openspec/changes/support-ephemeral-native-aot/artifacts/task-2-4-boundary-openspec-provenance-2026-10-27.md",
                "a6c69937b197e814462d918f42735f02757c08579715d9619a80f3f9dd985ace"),
            ("openspec/changes/bound-dag-observer-admission/artifacts/sync-openspec-provenance-2026-12-02.md",
                "a11d262680d7fb4538ee1cbe4c68ce05de5093dc5184068fa0a94e93ce253efc"),
            ("openspec/changes/define-durable-state-unavailability/artifacts/contract-openspec-provenance-2026-12-03.md",
                "8b1434d78f7506248328f24491dd00910f2f543dc76de1a54780a32c613616f1"),
            ("openspec/changes/define-durable-state-unavailability/artifacts/sync-openspec-provenance-2026-12-03.md",
                "fc94d0a12c2605ae180bf28d4fd657ccc9679bc1f0b9ad4ec6659ec3ffc9a8a8"),
            ("openspec/changes/verify-dag-production-histories/artifacts/verification-openspec-provenance-2026-12-11.md",
                "a865824c48e32eb359c72610f623b2ac887a199a55f99f19c49abde893b04e4e"),
            ("openspec/changes/reconcile-openspec-change-history/artifacts/recovery-openspec-provenance-2026-12-12.md",
                "f4d6f5e10eade9bb438f64f27aae92e620e1557502a168bd725ab941261e4e6d"),
            ("openspec/changes/verify-dag-execution-contract/artifacts/sync-openspec-provenance-2026-12-11.md",
                "9affe077091f7af326bcbb5b6da8358d0bb93cee68d46a4a5e1e812882b2fb87"),
            ("openspec/changes/reconcile-openspec-change-history/artifacts/migration-openspec-provenance-2026-12-12.md",
                "cae132f415df262eb3c6456bb65eb028fbc666bd22a72d1c254cb24b08681845"),
            ("openspec/changes/add-engine-verification-pilots/artifacts/verification-openspec-provenance-2026-12-11.md",
                "574f50008ed69d52b14a03300ea13394495657ac77b6e5e9d31b3da51ab9290e"),
            ("openspec/changes/reconcile-openspec-change-history/artifacts/engine-integration-openspec-provenance-2026-12-12.md",
                "88b41d7336a91675b90ff3f8bf8e672edef0d2e6289baf0e8b0f1808e228b93e"),
            ("openspec/changes/serialize-workflow-instance-execution/artifacts/pending-openspec-provenance-2026-12-19.md",
                "f1299144e94cb82643545e54312dcf08ac4decb60cea88895d739803bdea1b52"),
            ("openspec/changes/serialize-workflow-instance-execution/artifacts/sync-openspec-provenance-2026-12-19.md",
                "c9c970d0571e8eeb19fb910a80802a304c38ff3d5212b577c0e80edee53a6081"),
            ("openspec/changes/support-typed-event-subscriptions/artifacts/sync-openspec-provenance-2026-12-19.md",
                "247d5d7713849b294a246d9ca11fddadff5a9998623c769cd688989541d08896"),
            ("openspec/changes/manage-workflow-dead-letters/artifacts/sync-openspec-provenance-2026-12-19.md",
                "15800b547131cf30a513976a2aa2ae8a390b2f787b1285e77aef04558ac72490"),
            ("openspec/changes/manage-workflow-dead-letters/artifacts/strict-openspec-provenance-2026-12-19.md",
                "075043c7aecf4c7c71ff4cd93f291c22c3aad102d947d34c5c5eccfac3dabbd9"),
            ("openspec/changes/define-protected-execution-lifecycle/artifacts/pending-openspec-provenance-2026-12-20.md",
                "ee343a24acf8d3853ae37b136fd8aeaaec735501486ce1de828d16a21a2ce097"),
            ("openspec/changes/define-protected-execution-lifecycle/artifacts/review-pending-openspec-provenance-2026-12-20.md",
                "72ecbacf28793b9a93e55aec835fe77e11b87862c40889c4824b92c91245dbdd"),
            ("openspec/changes/define-protected-execution-lifecycle/artifacts/sync-openspec-provenance-2026-12-20.md",
                "0e4c39f1a8f84f5ba6f4e0df527481d31a5ca7fd3a2b0f648d272924816e9087"),
            ("openspec/changes/define-protected-execution-lifecycle/artifacts/sync-scenarios-openspec-provenance-2026-12-20.md",
                "503b39d538ce87de7895ff8e5d08ffb23142e64873bd7007b534b67a6890c771"),
            ("openspec/changes/unify-durable-continuation-scheduling/artifacts/pending-openspec-provenance-2026-12-21.md",
                "573827965beb5c5cbfb6be76ebcc333ac83a008537842a73eec3d58156f46a56"),
            ("openspec/changes/unify-durable-continuation-scheduling/artifacts/sync-openspec-provenance-2026-12-21.md",
                "cdcf51433b61ab9f34c2127c92bbd2ea21dd435ff332a376fcba9b3e4eb48233"),
            ("openspec/changes/bound-durable-continuation-grouping/artifacts/pending-openspec-provenance-2026-12-21.md",
                "d9b3323510befb70e3291f2aaaff93fc58d7a025e857069fe77ef65efd2a33fe"),
            ("openspec/changes/configure-durable-host-policies/artifacts/pending-openspec-provenance-2026-12-21.md",
                "6f3312b3bc71feb8c5a7b642cf1deb61b1af5513a4e46d3eab6e7d52a5b8e718"),
            ("openspec/changes/configure-durable-host-policies/artifacts/sync-openspec-provenance-2026-12-21.md",
                "becc29cf43761271c34bfa54cf983991ea62ec44aed8e54277422e48c1c239bf"),
            ("openspec/changes/configure-durable-host-policies/artifacts/pre-rc-openspec-provenance-2026-12-21.md",
                "438cf43db445e4ac8920e95d1b0dfa87929d85554a1e6b6787dc82a58b75ba7a"),
            ("openspec/changes/isolate-workflow-storage-contention/artifacts/pending-openspec-provenance-2026-12-21.md",
                "974344601e1fd386aade8289ab645ddeea850b69c004af34e2d6c09910328055"),
            ("openspec/changes/isolate-workflow-storage-contention/artifacts/sync-openspec-provenance-2026-12-21.md",
                "6bb20ce3e715335cfed83623e98574d8588eea5e1a042777ba49ad5c2c7a37c2"),
            ("openspec/changes/optimize-postgresql-workflow-storage/artifacts/pending-openspec-provenance-2026-12-22.md",
                "c232096ba5cc462e5dcecd1af1c876b47389499c5ed89571720ebc5dfe5ef379"),
            ("openspec/changes/optimize-postgresql-workflow-storage/artifacts/sync-openspec-provenance-2026-12-22.md",
                "8f1044b1390469a29dd23ef59b1a07f40c5e940be5390a990745d312bd54b82c"),
            ("openspec/changes/isolate-workflow-storage-contention/artifacts/strict-openspec-provenance-2026-12-22.md",
                "efa784670a99aa5f935608bb5164bf0b18df00f53df73e80d35098079248f58e"),
            ("openspec/changes/add-shared-execution-resource-limits/artifacts/pending-openspec-provenance-2026-12-22.md",
                "bf9915ffeca0a23835a5bce08fcdf0ea04fb85ea4fc7359f440beb732fd99f47"),
            ("openspec/changes/observe-durable-workflow-state/artifacts/pending-openspec-provenance-2026-12-23.md",
                "abb5444e98c73a54fcfd2320c07ed1f3f07f78ec6e4eb7d7358be4ab03785703"),
            ("openspec/changes/observe-durable-workflow-state/artifacts/sync-openspec-provenance-2026-12-23.md",
                "bda54bd4251e36493db2dcd85cbfa95c5aa27007904f16dbdeb246b0d7a8e659"),
            ("openspec/changes/serialize-lease-confirmation-outcomes/artifacts/pending-openspec-provenance-2026-12-24.md",
                "2157a9195f343fe52feaef9e9603bea12a9d123a15ae8547d6f5f10864700dc9"),
            ("openspec/changes/add-shared-execution-resource-limits/artifacts/stage-23-openspec-provenance-2026-12-23.md",
                "f0a31e37fb9f447e6903442a03af0d3a644f330db964d5ad113ac79e34023b86"),
            ("openspec/changes/serialize-lease-confirmation-outcomes/artifacts/sync-openspec-provenance-2026-12-24.md",
                "92a0068fd6d37aa157edf0bc79802b42cebfcf68fe430f05820e08e71e60a68e"),
            ("openspec/changes/add-shared-execution-resource-limits/artifacts/combined-openspec-provenance-2026-12-24.md",
                "78a7462c1a39b0c6a14f60039c14a05a5f605e178a8def79584a1735fc983133"),
            ("openspec/changes/validate-outbox-settlement-targets/artifacts/pending-openspec-provenance-2026-12-24.md",
                "7a744c5c2b35d0f7475847977bd9733a02b07295c0c9217307f0ad7ce00b61a5"),
            ("openspec/changes/validate-outbox-settlement-targets/artifacts/sync-openspec-provenance-2026-12-24.md",
                "82cfb809e59e0c39aa7e119e420e7c0bedb084c21f3a2c6dceb43c56fea98f5b"),
            ("openspec/changes/validate-outbox-settlement-targets/artifacts/combined-openspec-provenance-2026-12-27.md",
                "ef481fdce8f6adeb45eae7e4b9cb0ea6a0a413bfb49cabd4b62be838c24f51c3"),
            ("openspec/changes/centralize-internal-lifecycle-transitions/artifacts/pending-openspec-provenance-2026-12-24.md",
                "58ce2ca47cde47817cecf5573a40090c7ece4ade1cfd22fa4cacf06fad4802e0"),
            ("openspec/changes/centralize-internal-lifecycle-transitions/artifacts/sync-openspec-provenance-2026-12-24.md",
                "3733ba625d7833c1bac4442dea1177c06cf666328f577fa22d4c65acdc747010"),
            ("openspec/changes/centralize-internal-lifecycle-transitions/artifacts/combined-openspec-provenance-2026-12-31.md",
                "dcaedfc926665e5f5da74c25682b4a69c83ec1710a66da8cf8bb8186dfdcb2a2"),
            ("openspec/changes/admit-waiting-workflow-failure/artifacts/pending-openspec-provenance-2027-01-01.md",
                "5802adfe620dff4d99c38e96d5fcd2e2931d711b70cda6ed0d5fd3defef6362f"),
        ];
    private const string EmptyCorePublicApiBaseline =
        "# orcacore-public-api-v1\nassembly OrcaCore.Core\n";
    private static readonly string[] AuthoringLifecycleImplementationTypeNames =
    [
        "AuthoringSessionState",
        "AuthoringLifecycleSession",
        "AuthoringLifecycleHandle",
        "AuthoringLexicalToken",
        "AuthoringJoinToken",
        "WorkflowAuthoringSession"
    ];
    private static readonly string[] ActiveDocumentationExtensions = [".cs", ".md"];
    private static readonly string[] ImmutableDocumentationPrefixes = ["docs/archive/", "docs/review/"];
    private const string ImmutableDocumentHistoryFixturePath =
        "tests/OrcaCore.DeveloperSurface.Guards/Fixtures/immutable-document-history.json";
    private const string ImmutableDocumentHistoryRecordFormat =
        "ordinal path<TAB>LF-normalized byte length<TAB>lowercase SHA-256, LF-joined with one final LF";
    private const string ImmutableDocumentHistoryNormalization =
        "replace CRLF and lone CR bytes with LF before byte length and SHA-256";
    private const string ImmutableDocumentHistoryBaselineCommit =
        "261d578b11a4b2d09e033aa44c8123cbc4ec653e";
    private const int ImmutableDocumentHistoryBaselineCount = 427;
    private const int ImmutableDocumentHistoryBaselineBytes = 66_459;
    private const string ImmutableDocumentHistoryBaselineSha256 =
        "5be2e4560b568c6022015624420ae0a2b11966676ff499e4bff0095e5526e180";
    private static readonly (string Path, string Purpose)[] MutableHistoricalDocumentPaths =
    [
        (ImmutableDocumentationPrefixes[0] + "README.md", "active archive index"),
        (
            "docs/review/developer-facing-interface-phase-review-template.md",
            "active review template")
    ];
    private const string Task72CompletionDecision =
        "      **Completed:** `immutable-document-history.json` classifies every file under both historical\n" +
        "      roots as either part of the LF-normalized, committed-blob baseline, a universal append-only\n" +
        "      post-baseline record, or one of exactly two mutable surfaces: the active archive index and\n" +
        "      reusable review template. A guard-source count and digest pin only the fixed Task 7.2 baseline.\n" +
        "      Every later archive or review record belongs to one permanent append-only set. While uncommitted,\n" +
        "      the catalog's active freeze manifest must name the record; after checkpoint, every Git\n" +
        "      addition of that path must reproduce the catalogued normalized bytes. Re-adding identical\n" +
        "      content is allowed; any differing addition fails. The infrastructure guard derives every\n" +
        "      post-baseline addition from Git history and rejects missing, moved, modified, unclassified,\n" +
        "      or broadened records. Deletion or relocation first requires a separately reviewed\n" +
        "      tombstone mechanism, which the current contract does not provide.\n" +
        "      **Validation remediation:** the leased-retry fixtures now race `SecondStarted` against the\n" +
        "      real instance terminal status, not the inline `StartOrGetAsync` operation that can complete\n" +
        "      before scheduler notification; the source guard pins both call sites and snapshot boundary.\n" +
        "      The first body remains deliberately cancellation-ignoring so late-return fencing stays covered;\n" +
        "      terminal observation uses a delayed, bounded loop instead of tight or unbounded polling.\n" +
        "      The same remediation makes durable metric-catalog capture thread-safe under concurrent\n" +
        "      `MeterListener` publication and source-pins the `ConcurrentDictionary` boundary.\n" +
        "      **Review remediation:** Round 60 findings PP-1 and RR-1 are closed by the committed, normalized\n" +
        "      baseline and bounded terminal observation; all three Task 7.2 `REJECT` verdicts remain immutable\n" +
        "      and registered. SS-1 and TT-1 are closed by the family-independent append-only rule for both\n" +
        "      historical roots; UU-1 and VV-1 are closed by line-ending-stable source/manifest checks and\n" +
        "      exact deadline and baseline-count pins. **Second review remediation:** WW-1 is closed by\n" +
        "      reconciling every post-baseline Git addition back to the permanent catalog and current path;\n" +
        "      deletion or relocation now fails before and after commit. XX-1 is closed by stating precisely\n" +
        "      that the active manifest names each uncommitted record. **Post-approval hardening:** YY-1 is\n" +
        "      closed by using `--full-history` for both addition-history queries, including merged side-branch\n" +
        "      additions; ZZ-1 is closed by making Task 7.7 require immutable predecessor evidence and a reviewed\n" +
        "      tombstone mechanism before any relocation. **Second post-approval hardening:** AAA-1 is closed by\n" +
        "      accepting repeated additions only when every addition commit reproduces the catalogued normalized bytes.\n" +
        "      **Review carry-forward:** Task 7.1 finding OO-1 is closed by naming the two exact harmonization\n" +
        "      planning paths whose pre-finalization TSV rows intentionally predate their final text.";
    private const string Task72DesignDecision =
        "Task 7.2 makes immutable-history classification executable. A machine-readable catalog preserves an\n" +
        "LF-normalized baseline derived from the exact committed blobs at the Task 7.2 base. Guard source owns\n" +
        "that baseline's count and digest, so checkout line-ending transforms cannot redefine it. Every later\n" +
        "record under either historical root belongs to one family-independent permanent append-only set. While\n" +
        "uncommitted, the catalog's active freeze manifest must name the record. After checkpoint, every Git\n" +
        "addition of that path must reproduce the catalogued normalized bytes. Re-adding identical content is\n" +
        "allowed; any differing addition fails. The guard also derives every post-baseline addition from Git history\n" +
        "and requires that path to remain present and cataloged; deletion or relocation requires a separately reviewed\n" +
        "tombstone mechanism, which the current contract does not provide. Both Git addition-history queries use\n" +
        "`--full-history`, so a record added and later deleted on a merged side branch remains visible. The exact\n" +
        "active archive index and reusable review template remain the only mutable surfaces.";
    private const string Task72ValidationRemediationDecision =
        "Validation also replaces the leased-retry fixtures' second-attempt race against the inline start\n" +
        "operation with observation of the real workflow instance terminal state; the start operation can\n" +
        "complete before the scheduler publishes `SecondStarted`, while the persisted instance is the\n" +
        "authoritative completion boundary.\n" +
        "The first protected body remains cancellation-ignoring after physical release, retaining coverage of\n" +
        "late-return fencing without changing the runtime's select-once deadline arbitration. Terminal-status\n" +
        "observation is delayed and bounded so the test neither spins nor hangs when neither side progresses.\n" +
        "The same validation pass makes the durable metric-catalog listener use thread-safe collection\n" +
        "semantics because `MeterListener` may publish instruments concurrently.";
    private const string Task72ArchiveIndexDecision =
        "5. **Correct historical conclusions with a new dated superseding record.** Existing files under\n" +
        "   both historical-document roots are immutable; only this active archive index and the reusable\n" +
        "   review template are mutable. Add every new review or archive record to `appendOnlyRecords`. During\n" +
        "   its reviewed freeze, set `activeFreezeManifestPath` to the manifest that names every uncommitted\n" +
        "   record. The guard binds each record to that active freeze and, after checkpoint, requires every Git\n" +
        "   addition of that path to reproduce the catalogued normalized bytes. Re-adding identical content is\n" +
        "   allowed; any differing addition fails. Every committed post-baseline path must remain present\n" +
        "   and cataloged; deletion or relocation first requires an explicit reviewed tombstone mechanism. Update this index to route\n" +
        "   readers to the superseding record instead of rewriting the historical file.";
    private const string Task77ArchiveProvenanceDecision =
        "- [x] 7.7 Repair the Phase-0 kickoff prompt archive move by adding an explicit immutable archive\n" +
        "      provenance record that names the exact predecessor and commit; do not rename, delete, or edit\n" +
        "      an existing protected path. Any future history-preserving relocation first requires a separately\n" +
        "      reviewed tombstone mechanism, which the current Task 7.2 contract does not provide.";
    private const string Task77ArchiveRecord =
        "docs/archive/plans/developer-facing-interface-phase-00-kickoff-archive-provenance-2026-09-23.md";
    private const string Task77ArchiveRecordSha256 =
        "20be3dcd960c50feb7226e105366807ff2ad0058cbee10b5c02dd45b81eae983";
    private const string Task77Predecessor =
        "docs/implementation/developer-facing-interface-phase-00-kickoff-prompt-2026-07-15.md";
    private const string Task77ArchivedPrompt =
        "docs/archive/plans/developer-facing-interface-phase-00-kickoff-prompt-2026-07-15.md";
    private const string Task77PredecessorCommit =
        "ac46d99543daf85c0fa3234272997ba40f47f96b";
    private const string Task77MoveCommit =
        "ad9414088f1843dae09ef8a5d10caa8aca413561";
    private const string Task73DocumentationArtifact =
        "openspec/changes/harmonize-downstream-capability-specs/artifacts/" +
        "task-7-3-active-documentation-reconciliation-2026-09-18.md";
    private const string Task73DocumentationArtifactSha256 =
        "a1b897a8035e189ec9d418a5eef99285b996d5da32c021b001346585afcc047e";
    private const string Task73PinRefreshDecision =
        "Only the owner of a reviewed change that intentionally edits one of these 22 sources may refresh its " +
        "recorded hash. Task 7.4 or Section 8 may refresh a row only in the same frozen target that intentionally " +
        "edits the source and updates the artifact row, guard-source artifact digest, and review evidence; neither " +
        "may perform a mechanical follow-up refresh for an earlier unreviewed edit.";
    private const string Task73SourceSweepArtifact =
        "openspec/changes/harmonize-downstream-capability-specs/artifacts/" +
        "task-3-1-active-corpus-vocabulary-sweep-2026-08-18.md";
    private const string Task73CompletionDecision =
        "**Completed:** reconciled exactly 22 Task 3.1 sources to the approved Section 7B contract; " +
        "Task 7.4 retains the separate Orleans note and Task 7.5 retains recurring active-tree enforcement. " +
        "**Review remediation:** corrected caller-created inbound identity and application-registered dispatcher ownership; " +
        "restored unrelated timeout, collation, statistics, dynamic-wait, and dispatch-hook obligations; moved " +
        "AC-108/116/118/119/120 evidence to the real provider/product/hosting/engine tests; and pinned the " +
        "LF-normalized SHA-256 of every reconciled source through the guard-source-owned artifact digest.";
    private const string Task73VocabularyRemediationDecision =
        "**Task 7.5 review remediation:** DU-055 and AC-005 now use the exact current event-acceptance " +
        "and direct-terminal-rejection vocabulary; only rows 16 and 19 plus the guard-source artifact " +
        "digest were refreshed.";
    private static readonly string[] Task73ActiveDocumentationPaths =
    [
        "CLAUDE.md",
        "docs/eks-scheduler-handoff.md",
        "docs/end-to-end-plan.md",
        "docs/ephemeral-engine-developer-guide.md",
        "docs/ephemeral-engine-diagrams.md",
        "docs/implementation/00-stack-decisions.md",
        "docs/implementation/01-solution-architecture.md",
        "docs/implementation/02-engineering-conventions.md",
        "docs/implementation/developer-facing-interface-refactor-phased-plan-2026-07-14.md",
        "docs/normative-source-map.md",
        "docs/production-readiness.md",
        "docs/project-technical-overview.md",
        "docs/specs/01-concept-and-goals.md",
        "docs/specs/03-domain-model-and-glossary.md",
        "docs/specs/05-requirements-events-waits-timers.md",
        "docs/specs/06-requirements-durable-execution.md",
        "docs/specs/09-requirements-management-operations.md",
        "docs/specs/10-provider-model-and-extensibility.md",
        "docs/specs/12-acceptance-criteria.md",
        "docs/specs/13-phasing-and-open-questions.md",
        "docs/specs/14-driving-scenario-eks-job-scheduler.md",
        "docs/specs/16-requirements-durable-driver.md"
    ];
    private const string Task74ActiveBoundaryPath = "docs/orleans-engine/README.md";
    private const string Task74ActiveBoundarySha256 =
        "e4bf37e2b53b6c66d29a1028276a73237b16f0f665c353c21fb877a808270d8e";
    private const string Task74ArchiveRelativeRoot = "plans/orleans-engine-pre-v1/";
    private const int Task74ArchiveFileCount = 25;
    private const int Task74ArchiveRecordBytes = 2_497;
    private const string Task74ArchiveRecordSha256 =
        "c8a39515f7c8a8af49674e3d03f6733804b1455d2dc7f7dddee950b9b4a18da2";
    private const string Task74DocumentationArtifact =
        "openspec/changes/harmonize-downstream-capability-specs/artifacts/" +
        "task-7-4-orleans-boundary-reconciliation-2026-09-21.md";
    private const string Task74DocumentationArtifactSha256 =
        "a71dd9498c6f6763bc9e756e2f620edfecec18ea3f4015458de74f72669281fa";
    private const string Task74ReviewRemediationDecision =
        "**Review remediation:** the Task 7.4 artifact is whitespace-clean; the guard semantically " +
        "pins the numbered new-change prerequisite and Orleans-only adapter boundary, derives the " +
        "archived inventory from disk as well as the immutable fixture, and rejects any additional " +
        "active Orleans task-ledger block.";
    private const string Task74DesignReviewRemediationDecision =
        "Task 7.4 review remediation makes that boundary independent of a whole-document hash: the guard " +
        "pins the numbered new-change prerequisite and Orleans-only adapter ownership semantically, derives " +
        "the 25-file archive from disk as well as the immutable-history fixture, and permits no additional " +
        "active task-ledger block that mentions Orleans implementation work.";
    private const string Task75InitialFixtureCommit =
        "89e3ed55357e849852c1a0f6fefa2124433d7e30";
    private const string Task75InitialFixtureSha256 =
        "49a674d09d66d1bbc835e853b0d3368b135293106a239030c33b9e3ff65ccb2c";
    private const string Task75DocumentationArtifact =
        "openspec/changes/harmonize-downstream-capability-specs/artifacts/" +
        "task-7-5-active-tree-documentation-guard-2026-09-21.md";
    private const string Task75DocumentationArtifactSha256 =
        "c65a670e52804739ea5b2413b2883be38d457fdafd4c63298cd2304f1c0c17d8";
    private const string Task75ClassifierCatalogSha256 =
        "fa5cb2d5828f453a54311be5c8b77934bc7ca5fbf68c06de6571e334fea55c03";
    private const string Task75NaturalLanguageRegressionCatalogSha256 =
        "df9180ed2858bbe28e3d3e71326efd7ecfb86fb6b9157558922fe1b0c2218549";
    private const string Task75PostReviewHardeningArtifact =
        "openspec/changes/harmonize-downstream-capability-specs/artifacts/" +
        "task-7-5-post-review-hardening-2026-09-22.md";
    private const string Task75PostReviewHardeningArtifactSha256 =
        "1d07e76675cc6fea5e95c4d27e1f40c326fe8216c849f3231b8cee45ede5177f";
    private const string Task7475ReviewRemediationArtifact =
        "openspec/changes/harmonize-downstream-capability-specs/artifacts/" +
        "task-7-4-and-7-5-review-remediation-2026-09-22.md";
    private const string Task7475ReviewRemediationArtifactSha256 =
        "eb33c6dcc17259cee2957938d30bc77fd844af2981f4a23b96660cec56a59ffa";
    private static readonly string Task75CompletionDecision =
        "**Completed:** the recurring guard enumerates the evolving active contract corpus while excluding " +
        $"`{ImmutableDocumentationPrefixes[0]}` and `{ImmutableDocumentationPrefixes[1]}`, reuses the Task 3.1 artifact as the exact 23-source initial " +
        "stale-negative fixture, proves every initial source trips the classifier at the pre-reconciliation " +
        "commit, and requires zero positive removed/deferred calls or stale Section 7B claims now.";
    private static readonly string Task75DesignDecision =
        "Task 7.5 turns the Task 3.1 classifications into a recurring active-tree gate. The gate reuses the\n" +
        $"same evolving corpus and positive-call expressions as Task 7.1, excludes immutable `{ImmutableDocumentationPrefixes[0]}`\n" +
        $"and `{ImmutableDocumentationPrefixes[1]}` evidence, and pins the complete 23-source stale-negative fixture plus its historical\n" +
        "pre-reconciliation commit. The replay must equal the reviewed 56-result path/line/classifier record\n" +
        "and exercise every classifier, while the current active tree must produce no finding. Explicitly\n" +
        "superseded task/proposal sentences remain searchable history rather than being mistaken for current\n" +
        "guidance.";
    private const string Task75ReviewRemediationDecision =
        "**Review remediation:** the historical replay now pins all 56 exact path/line/classifier " +
        "findings, every classifier must appear, legacy event-client/method/result/status and natural " +
        "routing, publish, and pre-wait rewordings are covered, and the artifact's 86-source figure is " +
        "snapshot evidence rather than a live cardinality invariant.";
    private const string Task75DesignReviewRemediationDecision =
        "Task 7.5 review remediation broadens legacy event-surface, terminal-result, routing, publish, and " +
        "pre-wait phrase coverage. The artifact's 86-source value remains evidence of the reviewed snapshot, " +
        "not a live equality: benign additions and normal archival are accepted when the re-enumerated corpus " +
        "contains no positive removed/deferred call or stale Section 7B claim.";
    private const string Task75PostReviewHardeningDecision =
        "**Post-review hardening:** all eight OOO-1 natural-language regressions are executable probes, " +
        "and guard-source SHA-256 values pin both the complete classifier name/expression catalog and the " +
        "exact phrase/expected-classifier catalog so removing a tuple or probe cannot pass as a routine " +
        "refresh.";
    private const string Task75DesignPostReviewHardeningDecision =
        "Task 7.5 post-review hardening adds the eight OOO-1 natural-language forms as synthetic regressions\n" +
        "and pins both the ordered classifier name/expression catalog and the exact phrase/expected-classifier\n" +
        "catalog in guard source. Removing a classifier or synthetic regression and coherently refreshing its\n" +
        "historical rows and mutable artifact digest therefore remains red unless the same reviewed edit\n" +
        "explicitly changes the corresponding guard-owned digest.";
    private static readonly string[] Task75InitialStaleNegativePaths =
    [
        "CLAUDE.md",
        "docs/end-to-end-plan.md",
        "docs/eks-scheduler-handoff.md",
        "docs/ephemeral-engine-developer-guide.md",
        "docs/ephemeral-engine-diagrams.md",
        "docs/implementation/00-stack-decisions.md",
        "docs/implementation/01-solution-architecture.md",
        "docs/implementation/02-engineering-conventions.md",
        "docs/implementation/developer-facing-interface-refactor-phased-plan-2026-07-14.md",
        "docs/normative-source-map.md",
        "docs/orleans-engine/README.md",
        "docs/production-readiness.md",
        "docs/project-technical-overview.md",
        "docs/specs/01-concept-and-goals.md",
        "docs/specs/03-domain-model-and-glossary.md",
        "docs/specs/05-requirements-events-waits-timers.md",
        "docs/specs/06-requirements-durable-execution.md",
        "docs/specs/09-requirements-management-operations.md",
        "docs/specs/10-provider-model-and-extensibility.md",
        "docs/specs/12-acceptance-criteria.md",
        "docs/specs/13-phasing-and-open-questions.md",
        "docs/specs/14-driving-scenario-eks-job-scheduler.md",
        "docs/specs/16-requirements-durable-driver.md"
    ];
    private static readonly (string Name, string Expression)[] StaleSection7BClaimPatterns =
    [
        (
            "legacy event client",
            @"(?i)IWorkflowEventClient|DeliverToInstanceAsync"),
        (
            "non-buffering pre-wait delivery",
            @"(?i)(?:non-consuming|non-buffering)[^\n]{0,80}`?NoActiveWait`?|" +
            @"(?<!never\s)(?:returns?|yields?)\b[^\n]{0,120}`?NoActiveWait`?|" +
            @"`?NoActiveWait`?[^\n]{0,160}(?:writes?\s+no|does\s+not\s+consume|no\s+(?:pending|mailbox|inbox))|" +
            @"v1[ \t]+(?:does[ \t]+not|doesn't)[ \t]+buffer[ \t]+events|no[ \t]+pre-wait[ \t]+mailbox|" +
            @"(?:events?[^\n]{0,80}(?:arrive|arriving)[^\n]{0,80}before[^\n]{0,40}(?:a[ \t]+)?wait[^\n]{0,80}" +
            @"(?:drop|discard|redeliver)|does[ \t]+not[ \t]+buffer[ \t]+events?[ \t]+before[ \t]+a[ \t]+wait[ \t]+exists)"),
        (
            "deferred definition fanout",
            @"(?i)(?:definition(?:-targeted)?(?:[ \t]+event)?[ \t]+fanout|" +
            @"fanout[^.\n]{0,80}(?:instances?[^.\n]{0,40})?definition)[^.\n]{0,100}" +
            @"(?:(?:is|remains)[ \t]+(?:deferred|absent)|not[ \t]+(?:a[ \t]+)?" +
            @"(?:v1|delivery[ \t]+route|supported|available))"),
        (
            "superseded deferred list",
            @"(?i)(?:workflow-authored\s+`Publish`/`Cancel`|authored\s+`Publish`/`Cancel`|" +
            @"workflow-authored\s+`Publish`\s+or\s+self-`Cancel`)[\s\S]{0,120}" +
            @"definition-targeted\s+event\s+fanout"),
        (
            "deferred durable publish",
            @"(?i)does[ \t]+not[ \t]+approve[ \t]+workflow-authored[ \t]+`?Publish`?|" +
            @"(?:(?:workflow-authored|durable|authored)[ \t]+)?`?Publish`?[ \t]+(?:is|remains|stays)[ \t]+" +
            @"(?:deferred|absent|not[ \t]+(?:a[ \t]+)?(?:v1|supported|available))|" +
            @"publishing[ \t]+events?[ \t]+from[ \t]+a[ \t]+workflow[ \t]+is[ \t]+not[ \t]+" +
            @"(?:supported|available)(?:[ \t]+in[ \t]+v1)?"),
        (
            "two-route ingress",
            @"(?i)(?:exactly[ \t]+)?two(?:[ \t]+first-release)?(?:[ \t]+event|[ \t]+delivery)?" +
            @"[ \t]+routes?|two-route(?:/redelivery)?[ \t]+contract|" +
            @"(?:only|limited[ \t]+to)[^\n]{0,60}(?:instance|direct)[^\n]{0,60}" +
            @"(?:and|or)[^\n]{0,40}correlation[^\n]{0,40}rout(?:e|es|ing)|" +
            @"supports?[^\n]{0,60}instance[^\n]{0,60}(?:and|or)[^\n]{0,40}correlation[^\n]{0,40}" +
            @"(?:delivery|routing)[ \t]+only"),
        (
            "superseded delivery status",
            @"(?i)EventDeliveryStatus|EventDeliveryResult|" +
            @"event[ \t]+delivery[ \t]+(?:returns?|yields?)[^\n]{0,80}`?InstanceTerminal`?"),
        (
            "unapproved Section 7B",
            @"(?i)(?:pending[ \t]+Section[ \t]+7B|Section[ \t]+7B[ \t]+(?:is|remains)[ \t]+" +
            @"(?:a[ \t]+)?(?:proposal|pending|unapproved)|Section[ \t]+7B[ \t]+(?:is[ \t]+)?" +
            @"(?:not[ \t]+yet|never)[ \t]+approved|Section[ \t]+7B[ \t]+has[ \t]+not[ \t]+been[ \t]+" +
            @"approved[ \t]+yet)")
    ];
    private static readonly string[] Task75HistoricalContextExpressions =
    [
        @"(?i)\*\*BREAKING\*\*[ \t]+Replace[ \t]+`IWorkflowEventClient`",
        @"(?i)Replace[ \t]+`IWorkflowEventClient`[ \t]+with",
        @"(?i)Historical guard target superseded",
        @"(?i)Historical behavior target superseded",
        @"(?i)Completed against the superseded pre-7B contract"
    ];

    private const string HarmonizationTaskLedgerPath =
        "openspec/changes/harmonize-downstream-capability-specs/tasks.md";
    private const string HarmonizationDesignPath =
        "openspec/changes/harmonize-downstream-capability-specs/design.md";
    private const string Task65PostReviewHardeningDecision =
        "**Post-review hardening:** the companion's reviewed SHA-256 is now a guard-source constant,\n" +
        "      and the mutable public-contract fixture must equal that constant before the companion bytes are\n" +
        "      checked, closing review finding Y-1's coherent companion-plus-fixture re-pin path.";
    private const string Task65SecondReviewHardeningDecision =
        "**Second-review hardening:** the Task 6.5 corpus guard binds both this ledger decision and\n" +
        "      the design's guard-source ownership paragraph, so review finding Z-1 cannot recur after archival.";
    private const string Task65CompleteDesignDecision =
        "Task 6.5 resolves that decision by keeping the companion byte-unchanged. `AuthoringSessionState`,\n" +
        "the lifecycle session, lifecycle/join handles, lexical token, and shared workflow-authoring session\n" +
        "remain internal implementation types in `OrcaCore.Core`; that assembly's exact v1 API baseline has\n" +
        "no exported declarations. The existing twelve-assembly public API baseline independently rejects\n" +
        "any future visibility leak, while the companion continues to describe only application-authored\n" +
        "types and signatures. The companion's reviewed SHA-256 is owned by guard source; the mutable public-\n" +
        "contract fixture must reproduce that pin and cannot authorize coherent documentation drift by\n" +
        "re-pinning itself.";
    private const string FutureCapabilityRegistryDocumentPath =
        "docs/specs/13-phasing-and-open-questions.md";
    private const string FutureCapabilityRegistrySourceMapTarget =
        "specs/13-phasing-and-open-questions.md";
    private const string FutureCapabilityRegistryHeading =
        "## 13.4 Future-capability registry";
    private const string FutureCapabilityRegistrySectionIdentity =
        "§13.4 \"Future-capability registry\"";
    private const string DeferredCapabilitiesHeading = "### Deferred capabilities";
    private const string RemovedConceptsHeading = "### Removed concepts";
    private const string FutureCapabilityRegistryTableHeading =
        "| Capability | Future amendment must close |";
    private const string FutureCapabilityRegistryCrossReference =
        "future-capability registry at `docs/specs/13-phasing-and-open-questions.md` " +
        "§13.4 (\"Future-capability registry\")";
    private const string LegacyFutureCapabilityRegistryHeading =
        "Explicitly deferred or removed capabilities";
    private const string LegacyFutureCapabilityRegistryAnchor =
        "#134-explicitly-deferred-or-removed-capabilities";
    private const string FutureCapabilityRegistryAnchor =
        "#134-future-capability-registry";
    private const string LegacyFutureCapabilityRegistryMismatchClaim =
        "nothing links the two terms";
    private const string DeferredCapabilitiesRequirement =
        "Deferred capabilities are documented without public placeholders";
    private const string SagaDeferredCapabilityRequirement =
        "Saga remains an explicit deferred capability";
    private const string Task66CompletionDecision =
        "**Completed:**\n" +
        "      `docs/specs/13-phasing-and-open-questions.md` §13.4 now uses the exact \"Future-capability\n" +
        "      registry\" name shared by canonical OpenSpec and its active owning deltas; the registry has a\n" +
        "      deferred-capability table and a separate removed-concepts subsection, and active guide links\n" +
        "      use the exact section anchor. Reshape task 9.6 retains ownership of final registry membership.";
    private const string Task66ReviewCarryForwardDecision =
        "**Review carry-forward:** Task 6.5 finding AA-1 is closed by pinning the complete design\n" +
        "      decision rather than only its final guard-source-ownership sentence.";
    private const string Task66PostReviewRemediationDecision =
        "**Post-review\n" +
        "      remediation:** a permanent guard-source catalog retains every superseded OpenSpec provenance\n" +
        "      artifact and its normalized hash; identifier-boundary checks keep `WaitLong` and `Yield` out\n" +
        "      of the deferred table regardless of Markdown spelling; and the dated Task 6.6 remediation\n" +
        "      record preserves the exact citation-only canonical/delta sync plus its actual approval order.";
    private const string Task66DesignDecision =
        "Task 6.6 gives that registry one exact cross-tree identity: `docs/specs/13-phasing-and-open-questions.md`\n" +
        "§13.4, \"Future-capability registry\". Its deferred-capability table records future promises and their\n" +
        "re-entry gates, while its separate removed-concepts subsection keeps retired names searchable\n" +
        "without treating them as future work. Canonical OpenSpec and the active deltas that still own those\n" +
        "requirements cite the same path and section name. Harmonization owns this name and cross-reference;\n" +
        "reshape task 9.6 remains the owner of final registry membership.";
    private const string Task66PostReviewDesignDecision =
        "Task 6.6 post-review remediation makes provenance refreshes append-only in effect: guard source\n" +
        "permanently catalogs every superseded provenance artifact path and normalized hash before the\n" +
        "mutable fixture points at its successor. Removed-concept classification uses identifier boundaries\n" +
        "rather than Markdown spelling. The dated remediation record also discloses that Task 6.6 authority\n" +
        "predated the canonical gate, while its citation-only canonical/delta sync was prepared before the\n" +
        "exact 22-path target received independent approval; it preserves the exact sync diff and subsequent\n" +
        "checkpoint, approval-evidence, and activation sequence without recasting it as approval-first work.";
    private const string Task66PostReviewRemediationArtifact =
        "openspec/changes/harmonize-downstream-capability-specs/artifacts/" +
        "task-6-6-post-review-remediation-2026-09-13.md";
    private const string Task66PostReviewRemediationArtifactSha256 =
        "913c6d286f89b3b3b7f52cae6776764392be7bd722d80a0eb15e77869a1e0b65";
    private const string Task66SecondPostReviewHardeningDecision =
        "**Second post-review hardening:** a separately pinned dated addendum preserves the literal\n" +
        "      backticks in both exact synchronization fragments; exhaustive provenance-artifact discovery\n" +
        "      requires every refresh record to be current or permanently catalogued; and removed-token\n" +
        "      checks cover the complete §13.4 future-work region before the removed-concepts subsection.";
    private const string Task66SecondPostReviewDesignDecision =
        "Task 6.6 second post-review hardening makes those controls exhaustive and byte-explicit. A dated\n" +
        "addendum preserves the literal backticks in the two citation-only synchronization fragments without\n" +
        "rewriting the approved remediation record. The provenance guard enumerates every top-level\n" +
        "`*openspec-provenance-*.md` artifact and requires each to be either the fixture's current record or a\n" +
        "permanently catalogued predecessor. Removed-concept tokens are rejected across the complete §13.4\n" +
        "future-work region before the removed-concepts subsection, including its preamble.";
    private const string Task66SecondPostReviewHardeningArtifact =
        "openspec/changes/harmonize-downstream-capability-specs/artifacts/" +
        "task-6-6-second-post-review-hardening-2026-09-14.md";
    private const string Task66SecondPostReviewHardeningArtifactSha256 =
        "caa1151583da9503a70993b20a769342040bcc162c1788719dbb44488e8d3096";
    private const string DocumentationRoot = "docs";
    private const string OpenSpecChangesRoot = "openspec/changes";
    private const string OpenSpecChangesPathPrefix = "openspec/changes/";
    private const string CanonicalOpenSpecSpecsRoot = "openspec/specs";
    private const string CanonicalOpenSpecSpecsPathPrefix = "openspec/specs/";
    private const string OpenSpecSpecFileName = "spec.md";
    private const string ActiveChangeSpecsDirectoryName = "specs";
    private const string ArchivedChangesDirectoryName = "archive";
    private const string OpenSpecProvenanceArtifactNameFragment = "openspec-provenance-";
    private const string Task71PositiveCallScanArtifact =
        "openspec/changes/harmonize-downstream-capability-specs/artifacts/" +
        "task-7-1-active-guide-positive-call-scan-2026-09-14.md";
    private const string Task71PositiveCallScanArtifactSha256 =
        "55bda56ed62a6b0cf7664a26f0331d35d37b0e207d1352f27fb37808e9b954c4";
    private const string Task71PositiveCallSourceRecord =
        "openspec/changes/harmonize-downstream-capability-specs/artifacts/" +
        "task-7-1-active-guide-positive-call-source-record-2026-09-15.tsv";
    private const int Task71PositiveCallSourceRecordRows = 86;
    private const int Task71PositiveCallSourceRecordBytes = 10_655;
    private const string Task71PositiveCallSourceRecordSha256 =
        "56b6d27ece05d0ff536d9ca5114ba3e1856f0f3288f4bf5226bab341e36963f2";
    private const string Task71CompletionDecision =
        "**Completed:** the 2026-09-14 rerun enumerates 86 active contract sources and reports zero\n" +
        "      positive removed/deferred API call forms. The executable guard rescans the evolving active\n" +
        "      corpus, requires the three active guide notes to link to §13.4, and closes review findings\n" +
        "      HH-1 and II-1 through recursive provenance discovery and exact removed-subsection boundaries.";
    private const string Task71DesignDecision =
        "Task 7.1 re-runs the original positive-call classification over root guidance, active documentation,\n" +
        "canonical OpenSpec, and active change proposals, designs, ledgers, and deltas. The dated checkpoint\n" +
        "record reports zero positive call forms while preserving concise deferred-capability notes and exact\n" +
        "§13.4 re-entry links in the ephemeral, Kubernetes scheduler, and Orleans guides. The same slice closes\n" +
        "Task 6.6 findings HH-1 and II-1: provenance-artifact discovery is recursive across all of\n" +
        "`openspec/changes/**`, and removed identifiers are prohibited everywhere outside the exact removed-\n" +
        "concepts subsection rather than treating every later subsection as removed territory.";
    private const string Task71ReviewRemediationDecision =
        "      **Review remediation:** both rejected Task 7.1 freezes retain separate raw-order manifests and\n" +
        "      byte-pinned requests and verdicts. The final companion record is ordinal-path sorted, LF-only,\n" +
        "      10,655 bytes, 86 rows, and SHA-256 `56b6d27ece05d0ff536d9ca5114ba3e1856f0f3288f4bf5226bab341e36963f2`;\n" +
        "      the guard validates that order and the scan artifact's exact real companion path.";
    private const string Task71ReviewRemediationDesignDecision =
        "The Task 7.1 review remediation preserves each rejected target under its own immutable raw-order\n" +
        "manifest while byte-pinning the request and `REJECT` verdict that produced it. The final source-record\n" +
        "companion uses ordinal path comparison and the executable guard enforces its 86-row order, LF-only\n" +
        "encoding, exact digest, and the scan artifact's exact real companion path. The companion is a\n" +
        "pre-finalization scan snapshot: its\n" +
        "`openspec/changes/harmonize-downstream-capability-specs/design.md` and\n" +
        "`openspec/changes/harmonize-downstream-capability-specs/tasks.md` rows intentionally predate their\n" +
        "final self-describing remediation text and therefore do not represent the checkpoint-tree digest.";
    private static readonly string[] ActiveCorpusRootDocumentPaths = ["CLAUDE.md", "README.md"];
    private static readonly string[] ActiveChangePlanningFileNames = ["proposal.md", "design.md", "tasks.md"];
    private static readonly (string Name, string Expression)[] PositiveRemovedOrDeferredCallPatterns =
    [
        ("WaitLong", @"(?<![\p{L}\p{Nd}_])WaitLong\s*\("),
        ("Yield", @"(?<![\p{L}\p{Nd}_])Yield\s*\("),
        ("WhenFirst", @"(?<![\p{L}\p{Nd}_])WhenFirst\s*\("),
        ("Saga", @"(?<![\p{L}\p{Nd}_])Saga\s*\("),
        ("RunExternalJob", @"(?<![\p{L}\p{Nd}_])RunExternalJob\s*\("),
        ("RunChild", @"(?<![\p{L}\p{Nd}_])RunChild\s*\("),
        ("RunChildren", @"(?<![\p{L}\p{Nd}_])RunChildren\s*\("),
        ("management operation", @"\.(?:Pause|Resume|Archive|Purge|Cancel)\s*\(")
    ];
    private static readonly string[] RemovedConceptRegistryNames = ["WaitLong", "Yield"];
    private static readonly string[] FutureCapabilityRegistryGuidePaths =
    [
        "docs/eks-scheduler-handoff.md",
        "docs/ephemeral-engine-developer-guide.md",
        "docs/orleans-engine/README.md"
    ];
    private static readonly (string CanonicalPath, string DeltaPath, string Requirement)[]
        FutureCapabilityRegistryRequirementBindings =
        [
            (
                "openspec/specs/developer-facing-surface/spec.md",
                "openspec/changes/reshape-developer-facing-interfaces/specs/developer-facing-surface/spec.md",
                DeferredCapabilitiesRequirement),
            (
                "openspec/specs/saga-orchestration/spec.md",
                "openspec/changes/reshape-developer-facing-interfaces/specs/saga-orchestration/spec.md",
                SagaDeferredCapabilityRequirement)
        ];

    private static readonly string[] Task52CanonicalSpecPaths =
    [
        "openspec/specs/management-and-querying/spec.md",
        "openspec/specs/quality-and-verification/spec.md",
        "openspec/specs/repository-foundation/spec.md"
    ];

    private static readonly string[] RequiredPostGateStages =
    [
        "amendment-approval",
        "canonical-open-spec",
        "numbered-requirements",
        "acceptance-criteria",
        "implementation-tasks",
        "executable-evidence",
        "refreeze",
        "independent-approval"
    ];

    [Fact]
    [Trait("Evidence", "Task810")]
    public void ReviewManifests_PreserveRawGitOrderOrDiscloseSetOnlyEvidence()
    {
        var root = FixtureDefinitions.RepositoryRoot();
        var checkpoint = FixtureDefinitions.Read<ReviewManifestProvenanceCheckpoint>(
            ReviewManifestProvenanceFixture);
        checkpoint.SchemaVersion.Should().Be(11);
        checkpoint.Entries.Select(entry => entry.Task).Should().OnlyHaveUniqueItems();
        checkpoint.Entries.Select(entry => entry.ManifestPath).Should().OnlyHaveUniqueItems();
        checkpoint.RejectedFreezes.Select(freeze => freeze.Id).Should().OnlyHaveUniqueItems();
        checkpoint.RejectedFreezes.Select(freeze => freeze.ManifestPath).Should().OnlyHaveUniqueItems();
        checkpoint.RejectedFreezes.Select(freeze => freeze.RequestPath).Should().OnlyHaveUniqueItems();
        checkpoint.RejectedFreezes.Select(freeze => freeze.VerdictPath).Should().OnlyHaveUniqueItems();
        checkpoint.ArchivedFreezes.Select(freeze => freeze.Id).Should().OnlyHaveUniqueItems();
        checkpoint.ArchivedFreezes.Select(freeze => freeze.ManifestPath).Should().OnlyHaveUniqueItems();
        File.Exists(Path.Combine(
            root,
            ReviewManifestCurrentMatchRefreshScript.Replace('/', Path.DirectorySeparatorChar)))
            .Should().BeTrue(
                "the freeze procedure must provide an executable current-match refresh before validation");

        ValidateCommitRealFreezeProjection(root);
        ValidateActiveFreezeContentRecordSemantics();
        ValidateActiveFreezeContentRecordBuilders(root);
        ValidateMissingApprovalStateSemantics();
        ValidateReviewAuthoritySemantics();

        var reviewRoot = Path.Combine(root, "docs", "review");
        var discoveredManifests = Directory
            .EnumerateFiles(
                reviewRoot,
                "harmonize-downstream-capability-specs-task-*-dirty-manifest-*.txt",
                SearchOption.TopDirectoryOnly)
            .Select(path => RelativePath(root, path))
            .Order(StringComparer.Ordinal)
            .ToArray();
        var recordedManifestPaths = checkpoint.Entries
            .Select(entry => entry.ManifestPath)
            .Concat(checkpoint.RejectedFreezes.Select(freeze => freeze.ManifestPath))
            .Concat(checkpoint.ArchivedFreezes.Select(freeze => freeze.ManifestPath))
            .Concat(checkpoint.ActiveFreeze is null
                ? []
                : [checkpoint.ActiveFreeze.ManifestPath])
            .Where(path => Path.GetFileName(path).StartsWith(
                "harmonize-downstream-capability-specs-task-", StringComparison.Ordinal))
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToArray();
        recordedManifestPaths.Should()
            .Equal(
                discoveredManifests,
                "every harmonization task review manifest must receive an explicit raw-order or set-only disposition");

        foreach (var entry in checkpoint.Entries)
        {
            ValidateReviewManifestProvenance(root, entry);
            ValidateReviewVerdictEvidence(root, entry);
            ValidateReviewStateEvidence(root, entry);
        }

        var verdictEvidence = checkpoint.Entries
            .SelectMany(entry => entry.VerdictEvidence)
            .ToArray();
        foreach (var rejectedFreeze in checkpoint.RejectedFreezes)
        {
            ValidateRejectedReviewFreeze(root, rejectedFreeze);
        }

        foreach (var archivedFreeze in checkpoint.ArchivedFreezes)
        {
            ValidateArchivedReviewFreeze(root, archivedFreeze, verdictEvidence);
        }

        if (checkpoint.ActiveFreeze is not null)
        {
            ValidateActiveReviewFreeze(root, checkpoint.ActiveFreeze, checkpoint.Entries);
        }

        ValidateFinalHarmonizationCloseout(
            root,
            checkpoint.Entries.Single(entry => entry.Task == "8.1"));
        ValidateReshapeTask80RequirementGate(root);
    }

    private static void ValidateReshapeTask80RequirementGate(string root)
    {
        var mapping = NormalizeLineEndings(File.ReadAllText(Path.Combine(
            root,
            Task80RequirementGateArtifact.Replace('/', Path.DirectorySeparatorChar))));
        Sha256(mapping).Should().Be(
            Task80RequirementGateSha256,
            "the reviewed Task 8.0 cross-tree mapping must not drift before Section 8 source work");

        var ledger = NormalizeLineEndings(File.ReadAllText(Path.Combine(
            root,
            "openspec",
            "changes",
            "reshape-developer-facing-interfaces",
            "tasks.md")));
        Regex.Matches(ledger, @"(?m)^- \[x\] 8\.0\b")
            .Should().HaveCount(1, "the mapping gate must be recorded once in reshape");
        ledger.Should().Contain("`artifacts/task-8-0-section-8-requirement-gate-2026-09-26.md`");
        ledger.Should().Contain(
            "No 8.1–8.10 source work may start until this exact 8.0 target receives independent approval and its checkpoint.");
        ledger.Should().Contain(
            "Task 8.10 must replace physical-file acceptance credit with compiled-test evidence for DR-AC-008, AC-321, AC-528, AC-606–AC-618 and JS-AC-001–JS-AC-018.");

        var jsRequirements = Regex.Matches(mapping, @"(?m)^\| JS-\d{3} \|")
            .Select(match => match.Value[2..^2]);
        jsRequirements.Should().Equal(Enumerable.Range(1, 10).Select(index => $"JS-{index:000}"));
        var jsCriteria = Regex.Matches(mapping, @"(?m)^\| JS-AC-\d{3} \|")
            .Select(match => match.Value[2..^2]);
        jsCriteria.Should().Equal(Enumerable.Range(1, 18).Select(index => $"JS-AC-{index:000}"));
        mapping.Should().Contain("DU-033 partitions public events from internal continuations");
        foreach (var criterion in new[] { "DR-AC-008", "AC-321", "AC-528", "AC-317" })
        {
            Regex.Matches(mapping, $@"(?m)^\| {Regex.Escape(criterion)} \|")
                .Should().HaveCount(1, $"criterion {criterion} must have one explicit owner decision");
        }
        mapping.Should().Contain("AC-317's stale 8.4 attribution is removed");
        mapping.Should().Contain("DU-031 names internal DAG child-start commands");
        mapping.Should().Contain("DR-037 gives the internal dispatcher the disjoint claim");
        mapping.Should().Contain("| JS-003 | 8.2, 8.3, 8.5, 8.6 |");
        mapping.Should().Contain("| JS-AC-005 | 8.3, 8.6, 8.10 |");
        mapping.Should().Contain("| JS-AC-018 | 6.7, 8.6, 8.9, 8.10 |");

        var waivers = File.ReadAllText(Path.Combine(root, "tests", "OrcaCore.Core.Tests",
            "RepositoryGuardTests.cs"));
        var inMemoryAcceptanceSource = Path.Combine(root, "tests", "OrcaCore.Acceptance.Tests",
            "DevelopmentOnlyDurableProviderAcceptanceTests.cs");
        File.ReadAllText(inMemoryAcceptanceSource).Should().Contain("[Trait(\"AC\", \"AC-317\")]");
        waivers.Should().NotContain("[\"AC-317\"]");
        var required = Enumerable.Range(606, 13).Select(index => $"AC-{index:000}")
            .Concat(Enumerable.Range(1, 18).Select(index => $"JS-AC-{index:000}"))
            .Concat(["DR-AC-008", "AC-321", "AC-528"])
            .ToArray();
        foreach (var criterion in required)
            waivers.Should().NotContain($"[\"{criterion}\"]", "Task 8.10 uses the compiled case catalog");

        Regex.Matches(ledger, @"(?m)^[ \t]*-[ \t]+\[[xX]\][ \t]+8\.10\b")
            .Should().HaveCount(1, "the Section 8 ledger must record compiled acceptance verification");
        using var catalog = JsonDocument.Parse(File.ReadAllText(Path.Combine(
            root, "openspec/changes/reshape-developer-facing-interfaces/artifacts/task-8-10-cases.json")));
        var criteria = catalog.RootElement.GetProperty("criteria").EnumerateObject().ToArray();
        criteria.Select(row => row.Name).Should().BeEquivalentTo(required);
        criteria.Should().OnlyContain(row => row.Value.GetArrayLength() > 0);
        var cases = catalog.RootElement.GetProperty("cases").EnumerateObject().Select(row => row.Name);
        var coveredCases = criteria.SelectMany(row => row.Value.EnumerateArray()).Select(value => value.GetString());
        var controls = catalog.RootElement.GetProperty("controls").EnumerateArray().Select(value => value.GetString());
        cases.Should().BeEquivalentTo(coveredCases.Concat(controls).Distinct(StringComparer.Ordinal));
    }

    [Fact, Trait("Evidence", "Task810")]
    public void Section8_UsesCompiledStandaloneAndCombinedAttributes()
    {
        var guard = typeof(OpenSpecCorpusGuards);
        foreach (var method in new[]
        {
            nameof(Section8_UsesCompiledStandaloneAndCombinedAttributes),
            nameof(ReviewManifests_PreserveRawGitOrderOrDiscloseSetOnlyEvidence)
        })
        {
            var attributes = guard.GetMethod(method)!.GetCustomAttributesData();
            attributes.Should().ContainSingle(attribute => attribute.AttributeType == typeof(FactAttribute));
            attributes.Should().ContainSingle(attribute => attribute.AttributeType == typeof(TraitAttribute) &&
                Equals(attribute.ConstructorArguments[0].Value, "Evidence") &&
                Equals(attribute.ConstructorArguments[1].Value, "Task810"));
        }
        guard.GetMethod("ExcludedSection8Evidence").Should().BeNull("disabled source cannot earn acceptance credit");
    }

#if TASK810_DISABLED_CONTROL
    [Fact, Trait("Evidence", "Task810")]
    public void ExcludedSection8Evidence() => throw new InvalidOperationException("This test must not compile into the assembly.");
#endif

    private static void ValidateFinalHarmonizationCloseout(
        string root,
        ReviewManifestProvenanceEntry exitReview)
    {
        var audit = NormalizeLineEndings(File.ReadAllText(Path.Combine(
            root,
            Task81AuditArtifact.Replace('/', Path.DirectorySeparatorChar))));
        Sha256(audit).Should().Be(
            Task81AuditSha256,
            "the approved Task 8.1 audit must remain byte-stable after its active freeze is archived");

        var ledger = NormalizeLineEndings(File.ReadAllText(Path.Combine(
            root,
            "openspec",
            "changes",
            "harmonize-downstream-capability-specs",
            "tasks.md")));
        const string heading = "## 8. Final harmonization gate";
        var start = ledger.IndexOf(heading, StringComparison.Ordinal);
        start.Should().BeGreaterThanOrEqualTo(0);
        ledger.IndexOf(heading, start + heading.Length, StringComparison.Ordinal)
            .Should().Be(-1, "the final harmonization gate must have one ledger section");
        var closeout = ledger[start..];
        Sha256(closeout).Should().Be(
            FinalHarmonizationLedgerSectionSha256,
            "the approved audit and post-approval checkpoint accounting must remain reviewed evidence");
        foreach (var task in new[] { "8.1", "8.2", "8.3" })
        {
            Regex.Matches(closeout, $@"(?m)^- \[x\] {Regex.Escape(task)}\b")
                .Should().HaveCount(1, $"harmonization task {task} must be recorded complete exactly once");
        }

        exitReview.ReviewState.Should().Be(ApprovedReviewState);
        closeout.Should().Contain("`" + exitReview.CheckpointCommit + "`");
        closeout.Should().Contain("`" + exitReview.ApprovalEvidenceCommit + "`");
        closeout.Should().Contain(
            "it does not authorize reshape task 8.0 or",
            "the harmonization exit verdict does not grant Section 8 implementation authority");
    }

    [Fact]
    public void ReviewCheckpointProvenance_BlocksTask52CheckpointUntilTask51ApprovalExists()
    {
        var root = FixtureDefinitions.RepositoryRoot();
        var checkpoint = FixtureDefinitions.Read<ReviewManifestProvenanceCheckpoint>(
            ReviewManifestProvenanceFixture);
        var task51 = checkpoint.Entries.Single(entry => entry.Task == "5.1");
        var task52 = checkpoint.Entries.Single(entry => entry.Task == "5.2");
        ValidateReviewVerdictEvidence(root, task51);
        ValidateReviewStateEvidence(root, task51);
        ValidateReviewVerdictEvidence(root, task52);
        ValidateReviewStateEvidence(root, task52);

        task51.CheckpointCommit.Should().NotBeNullOrWhiteSpace();
        task51.CheckpointTree.Should().NotBeNullOrWhiteSpace();
        var commit = RunGit(root, "cat-file", "-e", $"{task51.CheckpointCommit}^{{commit}}");
        commit.ExitCode.Should().Be(0, "the Task 5.1 checkpoint under review must exist");
        var parent = RunGit(root, "rev-parse", $"{task51.CheckpointCommit}^");
        parent.ExitCode.Should().Be(0);
        parent.StandardOutput.Trim().Should().Be(task51.BaseCommit);
        var tree = RunGit(root, "rev-parse", $"{task51.CheckpointCommit}^{{tree}}");
        tree.ExitCode.Should().Be(0);
        tree.StandardOutput.Trim().Should().Be(task51.CheckpointTree);

        var originalManifest = ReadReviewManifest(root, task51.ManifestPath);
        var committedPaths = ReadCommittedPaths(root, task51.BaseCommit, task51.CheckpointCommit!);
        originalManifest.Lines
            .Select(ReviewManifestPath)
            .Order(StringComparer.Ordinal)
            .Should()
            .Equal(
                committedPaths,
                "the Task 5.1 checkpoint must contain exactly the files named by its frozen manifest");
        var blobContentRecord = BuildCommittedContentRecord(
            root,
            task51.CheckpointCommit!,
            originalManifest.Lines);
        Encoding.UTF8.GetByteCount(blobContentRecord).Should().Be(task51.CheckpointBlobContentRecordBytes);
        Sha256(blobContentRecord).Should().Be(task51.CheckpointBlobContentRecordSha256);
        var historicalContentRecord = BuildHistoricalContentRecord(
            task51.HistoricalDirtyContentRecordRows);
        historicalContentRecord.Should().Be(
            blobContentRecord,
            "Task 5.1's published dirty-worktree record is byte-identical to its committed blob projection");
        task51.HistoricalDirtyContentRecordBytes.Should().Be(
            task51.CheckpointBlobContentRecordBytes);
        task51.HistoricalDirtyContentRecordSha256.Should().Be(
            task51.CheckpointBlobContentRecordSha256);

        var task51Approvals = task51.VerdictEvidence
            .Where(evidence => evidence.Verdict == "APPROVE")
            .ToArray();
        var task51Rejections = task51.VerdictEvidence
            .Where(evidence => evidence.Verdict == "REJECT")
            .ToArray();
        ValidateTask52ContentDiscoverySemantics();
        var task52ContentMaterializationCommits =
            DiscoverTask52ContentMaterializationCommits(root, task51, task52);
        task52.PreApprovalContentCommits
            .Order(StringComparer.Ordinal)
            .Should()
            .Equal(
                task52ContentMaterializationCommits,
                "Task 5.2 content already landed in history must be discovered from the canonical " +
                "paths and checked ledger state, not inferred from a commit subject");
        task52.PreApprovalContentCommits.Should().OnlyHaveUniqueItems();
        task52.PreApprovalContentCommits.Should().OnlyContain(commitId =>
            Regex.IsMatch(commitId, "^[0-9a-f]{40}$", RegexOptions.CultureInvariant));

        switch (task51.ReviewState)
        {
            case MissingApprovalReviewState:
                task51.ApprovalEvidenceCommit.Should().BeNull(
                    "missing approval must not claim an approval-evidence checkpoint");
                task51.VerdictEvidence.Should().BeEmpty(
                    "a missing-review state may not conceal recorded review evidence");
                task52.CheckpointCommit.Should().BeNull(
                    "Task 5.2 cannot checkpoint on top of an unapproved Task 5.1 base");
                break;
            case RejectedReviewState:
                task51.ApprovalEvidenceCommit.Should().BeNull(
                    "rejected review evidence cannot be relabeled as an approval checkpoint");
                task51Approvals.Should().BeEmpty(
                    "Task 5.1 remains blocked until an immutable APPROVE verdict exists");
                task51Rejections.Should().NotBeEmpty(
                    "the rejected state must retain at least one immutable REJECT verdict");
                task52.CheckpointCommit.Should().BeNull(
                    "Task 5.2 cannot checkpoint on top of a rejected Task 5.1 provenance target");
                var rejectionPath = Path.Combine(
                    root,
                    task51.StateEvidencePath!.Replace('/', Path.DirectorySeparatorChar));
                var rejection = NormalizeLineEndings(File.ReadAllText(rejectionPath));
                rejection.Should().Contain("**Verdict:** **REJECT**");
                rejection.Should().Contain(task51.CheckpointCommit!);
                rejection.Should().Contain("Missing Task 5.1 independent-approval verdict");
                var taskLedger = NormalizeLineEndings(File.ReadAllText(Path.Combine(
                    root,
                    "openspec",
                    "changes",
                    "harmonize-downstream-capability-specs",
                    "tasks.md")));
                taskLedger.Should().Contain("- [ ] 5.2a **REMEDIATION REQUIRED:**");
                break;
            case ApprovalAwaitingEvidenceCommitReviewState:
                task51Approvals.Should().ContainSingle(
                    "the transition state must register exactly one external APPROVE verdict");
                task51Rejections.Should().NotBeEmpty(
                    "immutable rejection history remains part of the checkpoint provenance");
                task51.ApprovalEvidenceCommit.Should().BeNull(
                    "the evidence commit cannot be named until the verdict has first been committed");
                task52.CheckpointCommit.Should().BeNull(
                    "Task 5.2 remains blocked while approval evidence awaits its distinct commit");
                var awaitingLedger = NormalizeLineEndings(File.ReadAllText(Path.Combine(
                    root,
                    "openspec",
                    "changes",
                    "harmonize-downstream-capability-specs",
                    "tasks.md")));
                awaitingLedger.Should().Contain("- [ ] 5.2a **REMEDIATION REQUIRED:**");
                break;
            case ApprovedReviewState:
                task51Approvals.Should().ContainSingle(
                    "an approved Task 5.1 checkpoint must have exactly one immutable verdict");
                task51.ApprovalEvidenceCommit.Should().NotBeNullOrWhiteSpace(
                    "approval evidence must be preserved in a distinct repository checkpoint");
                task51.ReviewedTargetCommit.Should().NotBeNullOrWhiteSpace(
                    "approval must bind the exact independently reviewed Task 5.1 remediation target");
                var approvalCommit = RunGit(
                    root,
                    "cat-file",
                    "-e",
                    $"{task51.ApprovalEvidenceCommit}^{{commit}}");
                approvalCommit.ExitCode.Should().Be(0);
                var approvalAncestry = RunGit(
                    root,
                    "merge-base",
                    "--is-ancestor",
                    task51.ReviewedTargetCommit!,
                    task51.ApprovalEvidenceCommit!);
                approvalAncestry.ExitCode.Should().Be(0,
                    "Task 5.1 approval must be committed after its exact reviewed remediation target");
                var verdictRelativePath = task51Approvals[0].Path;
                var committedVerdict = RunGit(
                    root,
                    "show",
                    $"{task51.ApprovalEvidenceCommit}:{verdictRelativePath}");
                committedVerdict.ExitCode.Should().Be(0,
                    "the approval-evidence checkpoint must preserve the immutable Task 5.1 verdict");
                var verdict = NormalizeLineEndings(File.ReadAllText(Path.Combine(
                    root,
                    verdictRelativePath.Replace('/', Path.DirectorySeparatorChar))));
                verdict.Should().MatchRegex(
                    @"(?mi)^\*\*Verdict:\*\*[ \t]*(?:\*\*)?APPROVE(?:\*\*)?[ \t]*$");
                verdict.Should().Contain(task51.CheckpointCommit!);
                NormalizeLineEndings(committedVerdict.StandardOutput).TrimEnd('\n')
                    .Should().Be(verdict.TrimEnd('\n'),
                        "the working verdict must remain byte-content equivalent to its approval checkpoint");
                foreach (var preApprovalContentCommit in task52.PreApprovalContentCommits)
                {
                    var preApprovalAncestry = RunGit(
                        root,
                        "merge-base",
                        "--is-ancestor",
                        preApprovalContentCommit,
                        task51.ApprovalEvidenceCommit!);
                    preApprovalAncestry.ExitCode.Should().Be(0,
                        "pre-approval Task 5.2 content must be explicitly recorded as history before the approval checkpoint");
                }
                if (task52.CheckpointCommit is not null)
                {
                    var task52Ancestry = RunGit(
                        root,
                        "merge-base",
                        "--is-ancestor",
                        task51.ApprovalEvidenceCommit!,
                        task52.CheckpointCommit);
                    task52Ancestry.ExitCode.Should().Be(0,
                        "the approved Task 5.2 checkpoint must descend from committed Task 5.1 approval evidence");
                }
                break;
            default:
                throw new InvalidDataException(
                    $"Unsupported Task 5.1 review state '{task51.ReviewState}'.");
        }

        ValidateTask52ReviewTransition(root, task51, task52);
    }

    private static void ValidateTask52ReviewTransition(
        string root,
        ReviewManifestProvenanceEntry task51,
        ReviewManifestProvenanceEntry task52)
    {
        task51.ReviewState.Should().Be(
            ApprovedReviewState,
            "Task 5.2 review cannot advance until Task 5.1 approval evidence is activated");
        task51.ApprovalEvidenceCommit.Should().NotBeNullOrWhiteSpace();
        task52.ReviewedTargetCommit.Should().NotBeNullOrWhiteSpace(
            "Task 5.2 review state must bind its exact immutable target");
        var targetAncestry = RunGit(
            root,
            "merge-base",
            "--is-ancestor",
            task51.ApprovalEvidenceCommit!,
            task52.ReviewedTargetCommit!);
        targetAncestry.ExitCode.Should().Be(0,
            "the Task 5.2 reviewed target must descend from committed Task 5.1 approval evidence");

        var approvals = task52.VerdictEvidence
            .Where(evidence => evidence.Verdict == "APPROVE")
            .ToArray();
        var rejections = task52.VerdictEvidence
            .Where(evidence => evidence.Verdict == "REJECT")
            .ToArray();
        switch (task52.ReviewState)
        {
            case RejectedReviewState:
                approvals.Should().BeEmpty();
                rejections.Should().NotBeEmpty();
                task52.ApprovalEvidenceCommit.Should().BeNull();
                RequireOpenTask53(root);
                break;
            case ApprovalAwaitingEvidenceCommitReviewState:
                approvals.Should().ContainSingle();
                rejections.Should().NotBeEmpty();
                task52.ApprovalEvidenceCommit.Should().BeNull(
                    "the verdict checkpoint cannot name itself before it exists");
                RequireOpenTask53(root);
                break;
            case ApprovedReviewState:
                approvals.Should().ContainSingle();
                task52.ApprovalEvidenceCommit.Should().NotBeNullOrWhiteSpace();
                var evidenceCommit = RunGit(
                    root,
                    "cat-file",
                    "-e",
                    $"{task52.ApprovalEvidenceCommit}^{{commit}}");
                evidenceCommit.ExitCode.Should().Be(0);
                var evidenceAncestry = RunGit(
                    root,
                    "merge-base",
                    "--is-ancestor",
                    task52.ReviewedTargetCommit!,
                    task52.ApprovalEvidenceCommit!);
                evidenceAncestry.ExitCode.Should().Be(0,
                    "Task 5.2 approval evidence must follow its exact reviewed target");
                var approval = approvals.Single();
                var committedVerdict = RunGit(
                    root,
                    "show",
                    $"{task52.ApprovalEvidenceCommit}:{approval.Path}");
                committedVerdict.ExitCode.Should().Be(0,
                    "the Task 5.2 approval-evidence checkpoint must preserve the immutable verdict");
                var currentVerdict = NormalizeLineEndings(File.ReadAllText(Path.Combine(
                    root,
                    approval.Path.Replace('/', Path.DirectorySeparatorChar))));
                NormalizeLineEndings(committedVerdict.StandardOutput).TrimEnd('\n')
                    .Should().Be(currentVerdict.TrimEnd('\n'));
                break;
            default:
                throw new InvalidDataException(
                    $"Unsupported Task 5.2 review state '{task52.ReviewState}'.");
        }
    }

    private static void RequireOpenTask53(string root)
    {
        var ledger = NormalizeLineEndings(File.ReadAllText(Path.Combine(
            root,
            HarmonizationTaskLedgerPath.Replace('/', Path.DirectorySeparatorChar))));
        ledger.Should().Contain(
            "- [ ] 5.3 Verify reshape remains the sole active delta owner",
            "Task 5.3 must remain blocked until Task 5.2 approval evidence is activated");
    }

    [Fact]
    public void CanonicalSynchronizationGate_EnumeratesCapabilitiesDeltasAndRequirementOwners()
    {
        var root = FixtureDefinitions.RepositoryRoot();
        OpenSpec24History.VerifyMigration();
        OpenSpec24History.VerifyWaitingFailure();
        var waitingFailure = ResolveChangeRecord(root, "admit-waiting-workflow-failure");
        Sha256(NormalizeLineEndings(File.ReadAllText(Path.Combine(waitingFailure, "artifacts", "post-gate-amendment.json"))))
            .Should().Be("f3e6e666c18022b9fcfdff1749aebfe6fa031229b669d222e6be15153e663649");
        Sha256(NormalizeLineEndings(File.ReadAllText(Path.Combine(waitingFailure, "artifacts", "contracts.md"))))
            .Should().Be("b29b4f4e4c27d2d8682428f40def95545e85736ab331fd8a9979999cea442c33");
        var waitingFailureTasks = File.ReadAllLines(Path.Combine(waitingFailure, "tasks.md"));
        foreach (var task in new[] { "1.1", "1.2" })
            waitingFailureTasks.Should().ContainSingle(line => line.StartsWith($"- [x] {task} ", StringComparison.Ordinal));
        OpenSpec24History.VerifyInternalLifecycle();
        var lifecycle = ResolveChangeRecord(root, "centralize-internal-lifecycle-transitions");
        Sha256(NormalizeLineEndings(File.ReadAllText(Path.Combine(lifecycle, "artifacts", "post-gate-amendment.json"))))
            .Should().Be("5f03a7e306efb0375b0b6cb5b6e97c0ead3a7ee6632cc7a21e44d556b07cfa6d");
        Sha256(NormalizeLineEndings(File.ReadAllText(Path.Combine(lifecycle, "artifacts", "contracts.md"))))
            .Should().Be("26fd9590b4381b222e1c4609155b97467d1e682ab909e2e558dc2341ba85c526");
        var lifecycleTasks = File.ReadAllLines(Path.Combine(lifecycle, "tasks.md"));
        foreach (var task in new[] { "1.1", "1.2" })
            lifecycleTasks.Should().ContainSingle(line => line.StartsWith($"- [x] {task} ", StringComparison.Ordinal));
        OpenSpec24History.VerifyOutboxSettlement();
        var outboxChange = ResolveChangeRecord(root, "validate-outbox-settlement-targets");
        Sha256(NormalizeLineEndings(File.ReadAllText(Path.Combine(outboxChange, "artifacts", "post-gate-amendment.json"))))
            .Should().Be("7776c4b18f8194377d22658833aebca7326f8cf902aff7795968453f102ca962");
        Sha256(NormalizeLineEndings(File.ReadAllText(Path.Combine(outboxChange, "artifacts", "contracts.md"))))
            .Should().Be("2d02aedaca15bfc1aba5f33e40fc44b272285dd15eff3b14f387f841004ec933");
        var outboxTasks = File.ReadAllLines(Path.Combine(outboxChange, "tasks.md"));
        foreach (var task in new[] { "1.1", "1.2" })
            outboxTasks.Should().ContainSingle(line => line.StartsWith($"- [x] {task} ", StringComparison.Ordinal));
        OpenSpec24History.VerifyLeaseConfirmation();
        var confirmation = ResolveChangeRecord(root, "serialize-lease-confirmation-outcomes");
        Sha256(NormalizeLineEndings(File.ReadAllText(Path.Combine(confirmation, "artifacts", "post-gate-amendment.json"))))
            .Should().Be("2b1a3981ae51bf4cd96cf273bcf9dca2b92c46ac61ff71aad03933dd0952eafb");
        Sha256(NormalizeLineEndings(File.ReadAllText(Path.Combine(confirmation, "artifacts", "contracts.md"))))
            .Should().Be("5290b39d8226fd7e9a09a06da12c23dd778253579b0f5739ed3e092d4343af8e");
        Sha256(NormalizeLineEndings(File.ReadAllText(Path.Combine(confirmation, "artifacts", "qualification.md"))))
            .Should().Be("e5eef4403754f09f9ae5317bf68baa8332eea93011e0b5c81d828e00058fbad7");
        var confirmationTasks = File.ReadAllLines(Path.Combine(confirmation, "tasks.md"));
        foreach (var task in new[] { "1.1", "1.2", "2.1", "2.2", "2.3", "3.1", "3.2", "3.3", "3.4", "4.1", "4.2", "4.3" })
            confirmationTasks.Should().ContainSingle(line => line.StartsWith($"- [x] {task} ", StringComparison.Ordinal));
        OpenSpec24History.VerifyDurableTerminal();
        var terminalAmendment = ResolveChangeRecord(root, "observe-durable-workflow-state");
        Sha256(NormalizeLineEndings(File.ReadAllText(Path.Combine(terminalAmendment, "artifacts", "post-gate-amendment.json"))))
            .Should().Be("267576518f136a5de69037d2a092cd69ffb9aabdb4fc22fb8dab148204f1430a");
        Sha256(NormalizeLineEndings(File.ReadAllText(Path.Combine(terminalAmendment, "artifacts", "qualification.md"))))
            .Should().Be("936a420ef6b7e3cbccbbc97a5ab3787f772f078de4a7fe19b017d1aeed90c781");
        var terminalTasks = File.ReadAllLines(Path.Combine(terminalAmendment, "tasks.md"));
        foreach (var task in new[] { "1.1", "1.2", "1.3", "2.1", "2.2", "2.3", "2.4", "3.1", "3.2", "3.3", "3.4" })
            terminalTasks.Should().ContainSingle(line => line.StartsWith($"- [x] {task} ", StringComparison.Ordinal));
        Sha256(NormalizeLineEndings(File.ReadAllText(Path.Combine(terminalAmendment, "artifacts", "contracts.md"))))
            .Should().Be("b6b14df183d73a6e8aff86e5e24dde9a62b0412b715ddebb9620384168f801b1");
        OpenSpec24History.VerifyStorageIsolation();
        OpenSpec24History.VerifyPreRcDocumentation();
        OpenSpec24History.VerifyDurableGroupingAndHostPolicy();
        OpenSpec24History.VerifyLocalExecutionAndDagReplay();
        OpenSpec24History.VerifyProtectedLifecycleAmendments();
        ValidateR07ReplayOwnerSynchronization(root);
        Sha256(NormalizeLineEndings(File.ReadAllText(RequireNonEmptyFile(root,
            DurableDagChildContractArtifact, "durable DAG child/progression contract"))))
            .Should().Be(DurableDagChildContractSha256,
                "the complete reviewed bridge decisions remain pinned after the active freeze clears");
        Sha256(NormalizeLineEndings(File.ReadAllText(RequireNonEmptyFile(root,
            RejectedDurableDagChildContractArtifact, "rejected durable DAG contract history"))))
            .Should().Be(RejectedDurableDagChildContractSha256,
                "the rejected predecessor remains historical evidence, never silent authority");
        var openSpecRoot = Path.Combine(root, "openspec");
        var canonicalRoot = Path.Combine(openSpecRoot, "specs");
        var changesRoot = Path.Combine(openSpecRoot, "changes");

        var canonicalCapabilityDirectories = ReadCapabilityDirectories(canonicalRoot);
        canonicalCapabilityDirectories.Should().NotBeEmpty(
            "the canonical OpenSpec corpus must contain capability specifications");
        RequireSpecFiles(root, canonicalCapabilityDirectories, "canonical");
        var canonicalCapabilities = canonicalCapabilityDirectories
            .Select(GetDirectoryName)
            .ToHashSet(StringComparer.Ordinal);
        var canonicalRequirements = canonicalCapabilityDirectories.ToDictionary(
            GetDirectoryName,
            capabilityDirectory => ReadCanonicalRequirements(
                root,
                Path.Combine(capabilityDirectory, "spec.md"), beforeR07: true),
            StringComparer.Ordinal);

        var activeRequirementOwners = new List<RequirementOwner>();
        var activeDeltaRequirements = new List<DeltaRequirement>();
        var activeCapabilityDirectories = new List<string>();
        foreach (var changeRoot in Directory
                     .EnumerateDirectories(changesRoot)
                     .Where(path => !string.Equals(
                         GetDirectoryName(path),
                         "archive",
                         StringComparison.Ordinal))
                     .Order(StringComparer.Ordinal))
        {
            var proposalPath = Path.Combine(changeRoot, "proposal.md");
            if (!File.Exists(proposalPath))
            {
                throw new InvalidDataException(
                    $"Active change '{RelativePath(root, changeRoot)}' must contain proposal.md.");
            }

            var declaredCapabilities = ReadDeclaredCapabilities(root, proposalPath);
            var capabilityDirectories = ReadCapabilityDirectories(Path.Combine(changeRoot, "specs"));
            RequireSpecFiles(root, capabilityDirectories, "active");
            ReconcileDeclaredCapabilities(root, changeRoot, declaredCapabilities, capabilityDirectories);

            var unexplainedMissingCapabilities = declaredCapabilities
                .Where(capability =>
                    capability.Kind == CapabilityKind.Modified &&
                    !canonicalCapabilities.Contains(capability.Name))
                .Select(capability => capability.Name)
                .Order(StringComparer.Ordinal)
                .ToArray();
            if (unexplainedMissingCapabilities.Length > 0)
            {
                throw new InvalidDataException(
                    $"Active change '{RelativePath(root, changeRoot)}' modifies canonical capabilities " +
                    $"that do not exist: {string.Join(", ", unexplainedMissingCapabilities)}.");
            }

            activeCapabilityDirectories.AddRange(capabilityDirectories);
            foreach (var capabilityDirectory in capabilityDirectories)
            {
                var capability = GetDirectoryName(capabilityDirectory);
                var capabilityKind = declaredCapabilities
                    .Single(declared => string.Equals(
                        declared.Name,
                        capability,
                        StringComparison.Ordinal))
                    .Kind;
                var deltaRequirements = ReadDeltaRequirements(
                    root,
                    GetDirectoryName(changeRoot),
                    capability,
                    capabilityKind,
                    Path.Combine(capabilityDirectory, "spec.md"));
                activeDeltaRequirements.AddRange(deltaRequirements);
                activeRequirementOwners.AddRange(deltaRequirements.Select(requirement =>
                    new RequirementOwner(
                        requirement.Change,
                        requirement.Capability,
                        requirement.Requirement,
                        requirement.Operation.ToString().ToUpperInvariant())));
            }
        }

        activeCapabilityDirectories.Should().NotBeEmpty(
            "the active OpenSpec corpus must contain capability deltas");
        activeRequirementOwners.Should().NotBeEmpty(
            "every active delta must expose at least one requirement heading to the ownership scan");

        var postGateCheckpoint = FixtureDefinitions.Read<PostGateAmendmentCheckpoint>(
            "tests/OrcaCore.DeveloperSurface.Guards/Fixtures/post-gate-amendment-path.json");
        var beforeDagObserver = PriorDagObserverCanonical(root, canonicalRequirements);
        var support = ReadSqlSupportContract(root);
        var beforeSupport = PriorAmendmentCanonical(root, beforeDagObserver, support, SqlSupportSynchronized);
        ValidateAddressedWakeApproval(root);
        var recovery = ReadRecoveryContract(root);
        var beforeRecovery = PriorAmendmentCanonical(root, beforeSupport, recovery, RecoverySynchronized);
        var observation = ReadObservationContract(root);
        var beforeObservation = PriorAmendmentCanonical(root, beforeRecovery, observation, ObservationSynchronized);
        var fidelity = ReadFidelityContract(root);
        var previous = PriorValueFidelityCanonical(root, beforeObservation, fidelity);
        var storageBlock = ValidateStorageSuccessor(root, activeDeltaRequirements);
        var beforeStorage = activeDeltaRequirements.Where(item => item.Change != StorageChange).ToList();
        var typedSuccessors = ValidateTypedEventOwners(root, beforeStorage);
        var beforeTypedEvents = beforeStorage.Where(item => !IsTypedEventChange(item.Change)).ToList();
        var beforeDagObserverOwners = beforeTypedEvents.Where(item => item.Change != DagObserverChange).ToList();
        var earlierOwners = beforeDagObserverOwners.Where(item => item.Change != SqlSupportChange).ToList();
        var predecessors = earlierOwners.Where(item => item.Change != ValueFidelityChange && item.Change != ObservationChange && item.Change != RecoveryChange).ToArray();
        var registeredSuccessorKeys = ValidateProposedRequirementSuccessors(
            root,
            previous,
            predecessors,
            postGateCheckpoint);
        registeredSuccessorKeys.UnionWith(ValidateValueFidelityOwners(root, earlierOwners, beforeObservation, fidelity));
        registeredSuccessorKeys.UnionWith(ValidateObservationOwners(root, earlierOwners, observation));
        registeredSuccessorKeys.UnionWith(ValidateRecoveryOwners(root, earlierOwners, recovery));

        registeredSuccessorKeys.UnionWith(ValidateSqlSupport(root, beforeDagObserverOwners, support));
        registeredSuccessorKeys.UnionWith(ValidateDagObserverOwners(root, beforeTypedEvents));
        registeredSuccessorKeys.UnionWith(typedSuccessors);
        registeredSuccessorKeys.Should().Contain($"{StorageCapability}\0{StorageHeading}",
            "the keyed storage successor extends an existing SQL Server support chain");

        var duplicateOwners = activeRequirementOwners
            .GroupBy(
                owner => $"{owner.Capability}\0{owner.Requirement}",
                StringComparer.Ordinal)
            .Where(group => group.Count() > 1 && !registeredSuccessorKeys.Contains(group.Key))
            .OrderBy(group => group.Key, StringComparer.Ordinal)
            .Select(group =>
                $"{group.First().Capability} :: {group.First().Requirement} => " +
                string.Join(", ", group
                    .Select(owner => $"{owner.Change} [{owner.Operation}]")
                    .Order(StringComparer.Ordinal)))
            .ToArray();
        duplicateOwners.Should().BeEmpty(
            "only a source-pinned proposed post-gate successor may share an active heading; " +
            "unregistered duplicate owners were: {0}",
            string.Join("; ", duplicateOwners));

        ValidateChangeToCanonicalProvenance(
            root,
            canonicalCapabilityDirectories,
            canonicalRequirements,
            activeDeltaRequirements,
            activeCapabilityDirectories,
            storageBlock);

        ValidateDurableStateQuerySynchronization(root);
        ValidateV1ReleaseStatus(root);
        PreserveRuntimeConcurrencyStrayDisposition(root, changesRoot);
    }

    private static HashSet<string> ValidateProposedRequirementSuccessors(
        string root,
        IReadOnlyDictionary<string, IReadOnlyDictionary<string, CanonicalRequirement>> canonicalRequirements,
        IReadOnlyCollection<DeltaRequirement> activeRequirements,
        PostGateAmendmentCheckpoint checkpoint)
    {
        checkpoint.SchemaVersion.Should().Be(26);
        checkpoint.ProposedRequirementSuccessors.Should().Equal(
            ExactProposedDagSuccessors,
            "only the exact reviewed predecessor/successor headings may bypass sole active ownership");
        checkpoint.ApprovedPendingRequirementSuccessors.Should().Equal(
            ExactApprovedPendingDagSuccessors,
            "the approved-pending canonical targets must remain source-pinned independently of fixture edits");
        checkpoint.ApprovedPendingEvidence.Should().Be(
            ExactDagFriendApprovalEvidence,
            "the approved-pending transition must cite the real reviewed checkpoint and verdict commit");

        var evidence = checkpoint.ApprovedPendingEvidence;
        ValidateDagApprovalEvidence(root, evidence.ReviewedCheckpointCommit,
            evidence.ApprovalEvidenceCommit, evidence.ApprovalVerdictPath,
            evidence.ApprovalVerdictSha256, evidence.ApprovalTask);

        const string change = "admit-dag-authoring-friend-boundary";
        ValidateTaskReference(root, new PostGateTaskReference(change, evidence.ApprovalTask, CompleteTaskState));
        ValidateTaskReference(root, new PostGateTaskReference(change, evidence.CanonicalSyncTask, CompleteTaskState));
        ValidateTaskReference(root, new PostGateTaskReference(change, evidence.RegistryTransitionTask, CompleteTaskState));
        // ApprovedPending is retained history. Complete is admitted only through the
        // separately reviewed implementation checkpoint and its direct-child verdict.
        ValidateCompletedDagFriend(root, checkpoint.CompleteEvidence);

        var facadeKeys = ValidateProposedDagFacadeSeamSuccessors(root, canonicalRequirements, activeRequirements, checkpoint);
        canonicalRequirements = PriorDagFacadeCanonicalBlocks(root, canonicalRequirements, checkpoint);
        var keys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var successor in checkpoint.ProposedRequirementSuccessors)
        {
            var key = $"{successor.Capability}\0{successor.Requirement}";
            keys.Add(key).Should().BeTrue("proposed successor identities must be unique");
            successor.Stage.Should().Be(ProposedPostGateStage,
                "proposal-stage ownership does not imply amendment approval or source authority");

            ValidateActivePostGateOwners(root, activeRequirements, successor.Capability, successor.Requirement, checkpoint);
            var predecessor = ReadResolvedPostGateOwner(root, successor.PredecessorChange,
                successor.Capability, successor.Requirement);
            var amendment = ReadResolvedPostGateOwner(root, successor.Change,
                successor.Capability, successor.Requirement);
            predecessor.Operation.ToString().ToUpperInvariant().Should().Be(successor.PredecessorOperation);
            amendment.Operation.ToString().ToUpperInvariant().Should().Be(successor.SuccessorOperation);
            var approved = checkpoint.ApprovedPendingRequirementSuccessors.Single(item =>
                item.Capability == successor.Capability && item.Requirement == successor.Requirement);
            Sha256(predecessor.Block).Should().Be(approved.HistoricalCanonicalBlockSha256);
            Sha256(amendment.Block).Should().Be(approved.CanonicalBlockSha256);
            ClassifyPostGateProvenance(root, canonicalRequirements, predecessor, checkpoint).State.Should().Be(
                ProvenanceState.SupersededByApprovedSuccessor);
            ClassifyPostGateProvenance(root, canonicalRequirements, amendment, checkpoint).State.Should().Be(
                ProvenanceState.SupersededByApprovedSuccessor);

            var task = ValidateTaskReference(
                root,
                new PostGateTaskReference(successor.Change, successor.TurnsGreenTask, CompleteTaskState));
            task.Should().Contain($"`{successor.Capability}` (1)",
                "each approved requirement must retain its exact canonical-sync owner");
        }

        ValidateProposedRuntimeViewSuccessors(root, canonicalRequirements, activeRequirements, checkpoint);
        keys.UnionWith(ValidateProposedDagRunSuccessors(root, canonicalRequirements, activeRequirements, checkpoint));
        keys.UnionWith(ValidateProposedEphemeralFailureSettlementSuccessors(root, canonicalRequirements, activeRequirements, checkpoint));
        keys.UnionWith(facadeKeys);
        return keys;
    }

    internal static void ProjectDagFacadeSeamRegistryExtension(JsonObject current)
    {
        ProjectDagRunCompletionRegistry(current);
        ProjectContinuationRegistry(current);
        current["schemaVersion"]!.GetValue<int>().Should().Be(26);
        var options = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
        JsonNode.DeepEquals(current["proposedDagFacadeSeamSuccessors"], JsonSerializer.SerializeToNode(
            ExactProposedDagFacadeSeamSuccessors, options)).Should().BeTrue("only the five exact Complete rows may be projected");
        JsonNode.DeepEquals(current["dagFacadeCompleteEvidence"], JsonSerializer.SerializeToNode(
            ExactDagFacadeCompleteEvidence, options)).Should().BeTrue("Complete requires both real approval chains and owner activation authority");
        current.ContainsKey("ownerAuthorizedDagFacadeCandidate").Should().BeFalse("the draft execution marker must retire");
        current.Remove("proposedDagFacadeSeamSuccessors");
        current.Remove("dagFacadeCompleteEvidence");
        current["schemaVersion"] = 24;
    }

    private static void ProjectDagRunCompletionRegistry(JsonObject registry)
    {
        var options = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
        JsonNode.DeepEquals(registry["dagRunCompleteEvidence"],
            JsonSerializer.SerializeToNode(ExactDagRunCompleteEvidence, options)).Should().BeTrue();
        JsonNode.DeepEquals(registry["approvedDagRunSuccessors"],
            JsonSerializer.SerializeToNode(ExactCompleteDagRunSuccessors, options)).Should().BeTrue();
        registry.Remove("dagRunCompleteEvidence");
        registry["approvedDagRunSuccessors"] = JsonSerializer.SerializeToNode(ExactApprovedDagRunSuccessors, options);
    }

    private static HashSet<string> ValidateProposedDagFacadeSeamSuccessors(
        string root,
        IReadOnlyDictionary<string, IReadOnlyDictionary<string, CanonicalRequirement>> canonicalRequirements,
        IReadOnlyCollection<DeltaRequirement> activeRequirements,
        PostGateAmendmentCheckpoint checkpoint)
    {
        checkpoint.ProposedDagFacadeSeamSuccessors.Should().Equal(ExactProposedDagFacadeSeamSuccessors,
            "only five source-pinned Complete facade successors may coexist with their exact predecessor chains");
        checkpoint.DagFacadeCompleteEvidence.Should().Be(ExactDagFacadeCompleteEvidence);
        Sha256(File.ReadAllBytes(Path.Combine(root, ExactDagFacadeCompleteEvidence.OwnerDirectionPath)))
            .Should().Be(ExactDagFacadeCompleteEvidence.OwnerDirectionSha256);
        _ = DagFacadeApprovedHistory.SourcePaths(root);
        foreach (var task in new[] { "0.2", "1.2", "1.3", "2.7", "3.2" })
            ValidateTaskReference(root, new PostGateTaskReference(DagFacadeSeamChange, task, CompleteTaskState));
        ValidateTaskReference(root, new PostGateTaskReference("reshape-developer-facing-interfaces", "8.6", CompleteTaskState));
        var keys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var successor in checkpoint.ProposedDagFacadeSeamSuccessors)
        {
            keys.Add($"{successor.Capability}\0{successor.Requirement}").Should().BeTrue();
            successor.Stage.Should().Be(CompletePostGateStage);
            var predecessor = ReadResolvedPostGateOwner(root, successor.PredecessorChange,
                successor.Capability, successor.Requirement);
            var proposed = ReadResolvedPostGateOwner(root, successor.Change,
                successor.Capability, successor.Requirement);
            predecessor.Operation.ToString().ToUpperInvariant().Should().Be(successor.PredecessorOperation);
            proposed.Operation.ToString().ToUpperInvariant().Should().Be(successor.SuccessorOperation);
            proposed.CapabilityKind.Should().Be(CapabilityKind.Modified);
            Sha256(predecessor.Block).Should().Be(successor.PredecessorBlockSha256,
                "the immediate predecessor remains unchanged after facade Complete promotion");
            Sha256(proposed.Block).Should().Be(successor.ProposedBlockSha256,
                "fixture-only re-pinning cannot change a proposed facade block");
            var canonical = canonicalRequirements[successor.Capability][successor.Requirement];
            canonical.Block.Should().Be(proposed.Block,
                "the independently reviewed facade blocks remain synchronized at Complete");
            string[] chain = successor.PredecessorChange switch
            {
                RuntimeViewChange => ["reshape-developer-facing-interfaces", "admit-dag-authoring-friend-boundary", RuntimeViewChange, DagFacadeSeamChange],
                "expose-ephemeral-failures-and-settlement" => ["reshape-developer-facing-interfaces", successor.PredecessorChange, DagFacadeSeamChange],
                "reshape-developer-facing-interfaces" => [successor.PredecessorChange, DagFacadeSeamChange],
                _ => throw new InvalidDataException("Unregistered facade predecessor chain.")
            };
            ValidateResolvedPostGateOwnerChain(root, activeRequirements, successor.Capability, successor.Requirement, chain);
        }
        return keys;
    }

    private const string EphemeralFailureSettlementRegistry =
        "openspec/changes/expose-ephemeral-failures-and-settlement/artifacts/task-2-1-amendment-registry-2026-11-01.json";
    private const string EphemeralFailureSettlementRegistrySha256 = "37330c37abfb606af69fef227172dd1bc7a76220ca22173ca6d576080c2836aa";

    private static JsonDocument ReadEphemeralFailureSettlementRegistry(string root)
    {
        var bytes = File.ReadAllBytes(Path.Combine(root, EphemeralFailureSettlementRegistry));
        Sha256(bytes).Should().Be(EphemeralFailureSettlementRegistrySha256,
            "only this exact contract-approved, canonical-prepared registration is admitted");
        return JsonDocument.Parse(bytes);
    }

    private static HashSet<string> ValidateProposedEphemeralFailureSettlementSuccessors(
        string root,
        IReadOnlyDictionary<string, IReadOnlyDictionary<string, CanonicalRequirement>> canonicalRequirements,
        IReadOnlyCollection<DeltaRequirement> activeRequirements,
        PostGateAmendmentCheckpoint postGateCheckpoint)
    {
        const string change = "expose-ephemeral-failures-and-settlement";
        using var document = ReadEphemeralFailureSettlementRegistry(root);
        var record = document.RootElement;
        record.GetProperty("schemaVersion").GetInt32().Should().Be(2);
        record.GetProperty("stage").GetString().Should().Be("ContractApprovedCanonicalPreparedSourcePending");
        record.GetProperty("owningChange").GetString().Should().Be(change);
        record.GetProperty("baseCommit").GetString().Should().Be("0a8e375fbcf5005a2a2f491cf24dfbbd9d64c580");
        record.GetProperty("successorOperation").GetString().Should().Be("MODIFIED");
        record.GetProperty("canonicalSyncTask").GetString().Should().Be("2.1");
        record.GetProperty("canonicalReviewPending").GetBoolean().Should().BeTrue();
        record.GetProperty("sourceImplementationAuthorized").GetBoolean().Should().BeFalse();
        record.GetProperty("semanticApprovalEligible").GetBoolean().Should().BeTrue("zero pending text operations is eligibility, not review approval");
        foreach (var field in new[] { "canonicalApprovalEvidencePath", "sourceApprovalEvidencePath" })
            record.GetProperty(field).ValueKind.Should().Be(JsonValueKind.Null);
        const string checkpoint = "0cae922a1d68f4c55f9bfc19b50060bfcdbaaa83";
        const string verdictCommit = "7697c7981c02d03408cbccf9a2e0b9bade33ca14";
        const string verdictPath = "openspec/changes/expose-ephemeral-failures-and-settlement/artifacts/contract-external-independent-review-verdict-2026-10-29.md";
        record.GetProperty("checkpointCommit").GetString().Should().Be(checkpoint);
        record.GetProperty("checkpointParent").GetString().Should().Be("0a8e375fbcf5005a2a2f491cf24dfbbd9d64c580");
        record.GetProperty("checkpointTree").GetString().Should().Be("cf054886e39c20d9294b3baac55e58fa19c6bbdf");
        record.GetProperty("approvalEvidenceCommit").GetString().Should().Be(verdictCommit);
        record.GetProperty("verdictPath").GetString().Should().Be(verdictPath);
        record.GetProperty("verdictSha256").GetString().Should().Be("3e7fc94ef23e6c0130e23aecc349a71248b5da3f6c5992d178d2da78a6f12fd8");
        foreach (var lookup in new[]
        {
            (Revision: checkpoint + "^", Expected: "0a8e375fbcf5005a2a2f491cf24dfbbd9d64c580"),
            (Revision: checkpoint + "^{tree}", Expected: "cf054886e39c20d9294b3baac55e58fa19c6bbdf"),
            (Revision: verdictCommit + "^", Expected: checkpoint)
        })
        {
            var result = RunGit(root, "rev-parse", lookup.Revision);
            result.ExitCode.Should().Be(0, "failed Git lookups cannot become approval");
            result.StandardOutput.Trim().Should().Be(lookup.Expected);
        }
        var paths = RunGit(root, "diff-tree", "--no-commit-id", "--name-only", "-r", verdictCommit);
        paths.ExitCode.Should().Be(0);
        paths.StandardOutput.Trim().Should().Be(verdictPath);
        var verdict = File.ReadAllBytes(Path.Combine(root, verdictPath));
        Sha256(verdict).Should().Be("3e7fc94ef23e6c0130e23aecc349a71248b5da3f6c5992d178d2da78a6f12fd8");
        ReadGitBlob(root, verdictCommit, verdictPath).Should().Equal(verdict);
        var proposedPath = "openspec/changes/" + change + "/artifacts/contract-proposed-successors-2026-10-29.json";
        ReadGitBlob(root, checkpoint, proposedPath).Should().Equal(File.ReadAllBytes(Path.Combine(root, proposedPath)),
            "the approved proposed-stage artifact remains immutable history");
        var documentation = record.GetProperty("normativeDocumentationSuccessors").EnumerateArray().ToArray();
        documentation.Should().HaveCount(16);
        documentation.Select(row => row.GetProperty("path").GetString()).Should().OnlyHaveUniqueItems();
        foreach (var row in documentation)
        {
            var path = row.GetProperty("path").GetString()!;
            Sha256(NormalizeLineEndings(Encoding.UTF8.GetString(ReadGitBlob(root, verdictCommit, path))))
                .Should().Be(row.GetProperty("beforeSha256").GetString());
            Sha256(DagFacadeApprovedHistory.PriorDocument(root, path))
                .Should().Be(EphemeralFailureSettlementSourceReview.PublicationDocumentationHash(
                    root, path, row.GetProperty("afterSha256").GetString()!));
        }
        var ledger = EphemeralFailureSettlementSourceReview.CheckpointTaskLedger(root);
        Regex.Matches(ledger, @"(?m)^- \[x\] 1\.4\b").Should().ContainSingle();
        foreach (var task in new[] { "3.1", "3.2", "3.3", "3.4", "3.5", "3.6" })
            _ = ReadOpenTaskBlock(ledger, task);
        var shutdownSuccessor = ValidateShutdownStartReservations(root, canonicalRequirements, activeRequirements);
        canonicalRequirements = BeforeShutdownStartReservationSync(root, canonicalRequirements);
        var rows = record.GetProperty("proposedSuccessors").EnumerateArray().ToArray();
        rows.Should().HaveCount(9);
        var keys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var row in rows)
        {
            var capability = row.GetProperty("capability").GetString()!;
            var requirement = row.GetProperty("requirement").GetString()!;
            keys.Add(capability + "\0" + requirement).Should().BeTrue();
            var owners = activeRequirements.Where(item => item.Capability == capability && item.Requirement == requirement && item != shutdownSuccessor).ToArray();
            var facadeSuccessor = postGateCheckpoint.ProposedDagFacadeSeamSuccessors.SingleOrDefault(item =>
                item.Capability == capability && item.Requirement == requirement);
            DeltaRequirement predecessor;
            DeltaRequirement successor;
            if (facadeSuccessor is not null)
            {
                facadeSuccessor.Should().Be(ExactProposedDagFacadeSeamSuccessors.Single(item =>
                    item.Capability == capability && item.Requirement == requirement));
                facadeSuccessor.Stage.Should().Be(CompletePostGateStage);
                facadeSuccessor.PredecessorChange.Should().Be(change);
                ValidateResolvedPostGateOwnerChain(root, activeRequirements, capability, requirement,
                    ["reshape-developer-facing-interfaces", change, DagFacadeSeamChange]);
                predecessor = ReadResolvedPostGateOwner(root, row.GetProperty("predecessorChange").GetString()!, capability, requirement);
                successor = ReadResolvedPostGateOwner(root, change, capability, requirement);
            }
            else
            {
                owners.Should().HaveCount(2, "only the named predecessor and prepared successor may share this heading");
                predecessor = owners.Single(item => item.Change == row.GetProperty("predecessorChange").GetString());
                successor = owners.Single(item => item.Change == change);
            }
            predecessor.Operation.ToString().ToUpperInvariant().Should().Be(row.GetProperty("predecessorOperation").GetString());
            successor.Operation.Should().Be(RequirementOperation.Modified);
            successor.CapabilityKind.Should().Be(CapabilityKind.Modified);
            Sha256(predecessor.Block).Should().Be(row.GetProperty("predecessorBlockSha256").GetString());
            var historical = row.GetProperty("historicalCanonicalBlock").GetString()!;
            historical.Should().Be(predecessor.Block);
            Sha256(historical).Should().Be(row.GetProperty("historicalCanonicalBlockSha256").GetString());
            var prior = Encoding.UTF8.GetString(ReadGitBlob(root, checkpoint, "openspec/specs/" + capability + "/spec.md"));
            ReadRequirementBlocks(NormalizeLineEndings(prior).Split('\n'), "approved prior canonical", false)
                .Single(item => item.Requirement == requirement).Block.Should().Be(historical);
            Sha256(canonicalRequirements[capability][requirement].Block).Should().Be(row.GetProperty("canonicalBlockSha256").GetString());
            Sha256(successor.Block).Should().Be(row.GetProperty("successorBlockSha256").GetString());
            ClassifyProvenance(canonicalRequirements, successor).State.Should().Be(ProvenanceState.Synchronized);
        }
        var operations = record.GetProperty("synchronizedOperations").EnumerateArray().ToArray();
        operations.Should().HaveCount(12);
        operations.Select(row => row.GetProperty("capability").GetString() + "\0" + row.GetProperty("requirement").GetString())
            .Should().OnlyHaveUniqueItems();
        var canonicalFiles = record.GetProperty("canonicalFiles").EnumerateArray().ToArray();
        canonicalFiles.Select(file => file.GetProperty("path").GetString()).Should().Equal(
            canonicalRequirements.Keys.Except(["wait-ownership-model-verification", "ephemeral-continuation-ownership", "durable-resume-metadata"], StringComparer.Ordinal)
                .Order(StringComparer.Ordinal).Select(capability => "openspec/specs/" + capability + "/spec.md"),
            "the failure-settlement checkpoint predates the separately approved wait-ownership, E06 continuation and D01 metadata additions");
        foreach (var file in canonicalFiles)
            _ = EphemeralFailureSettlementReviewHistory.CanonicalBefore(root, file.GetProperty("path").GetString()!);
        foreach (var row in operations)
        {
            var capability = row.GetProperty("capability").GetString()!;
            var requirement = row.GetProperty("requirement").GetString()!;
            var successor = ReadResolvedPostGateOwner(root, change, capability, requirement);
            successor.Operation.ToString().ToUpperInvariant().Should().Be(row.GetProperty("operation").GetString());
            Sha256(successor.Block).Should().Be(row.GetProperty("blockSha256").GetString());
            canonicalRequirements[capability][requirement].Block.Should().Be(successor.Block);
        }
        return keys;
    }

    private const string ShutdownStartReservationChange = "clarify-ephemeral-start-shutdown";
    private const string ShutdownStartReservationCapability = "management-and-querying";
    private const string ShutdownStartReservationRequirement = "Ephemeral host shutdown closes admission atomically";
    private const string ShutdownStartReservationArtifacts = "openspec/changes/" + ShutdownStartReservationChange + "/artifacts/";

    private static JsonDocument ReadApprovedShutdownSpecSync(string root)
    {
        var bytes = File.ReadAllBytes(Path.Combine(root, ShutdownStartReservationArtifacts + "approved-sync-2026-11-15.json"));
        Sha256(bytes).Should().Be("cecaa57948e675c5cb4dc39cf65d0ca666fecc066160498401feafaebfb4e78b",
            "only the exact contract-approved synchronization is admitted");
        return JsonDocument.Parse(bytes);
    }

    internal static string BeforeShutdownStartReservationSync(string root, string path, string current)
    {
        var live = current;
        current = BeforeR07LegacyResizeCanonical(root, path, current);
        current = RuntimeCorrectnessDeclarationGuards.BeforeSynchronization(root, path, current);
        if (path is not (
            "openspec/specs/management-and-querying/spec.md" or
            "docs/specs/09-requirements-management-operations.md" or
            "docs/specs/12-acceptance-criteria.md"))
        {
            return current;
        }

        using var registry = ReadApprovedShutdownSpecSync(root);
        var row = registry.RootElement.GetProperty("documents").EnumerateArray()
            .Single(item => item.GetProperty("path").GetString() == path);
        // The live after-state must be the exact merged document. Pre-sync text
        // is accepted only by explicit commit-based historical readers, never here.
        live.Should().Be(NormalizeLineEndings(OpenSpec24History.ReadAllText(Path.Combine(root, path))));
        current.Should().Be(DagFacadeApprovedHistory.TextAt(root, DagFacadeApprovedHistory.Merge, path));
        var integrated = DagFacadeApprovedHistory.TextAt(root, DagFacadeApprovedHistory.IntegrationTip, path);
        Sha256(integrated).Should().Be(row.GetProperty("afterSha256").GetString());
        var baseline = registry.RootElement.GetProperty("contractApproval").GetString()!;
        var prior = NormalizeLineEndings(Encoding.UTF8.GetString(ReadGitBlob(root, baseline, path)));
        Sha256(prior).Should().Be(row.GetProperty("beforeSha256").GetString());
        return prior;
    }

    private static void ValidateShutdownStartReservationApprovals(string root)
    {
        using var registry = ReadApprovedShutdownSpecSync(root);
        var row = registry.RootElement;
        foreach (var document in row.GetProperty("documents").EnumerateArray())
        {
            var path = document.GetProperty("path").GetString()!;
            _ = BeforeShutdownStartReservationSync(root, path,
                NormalizeLineEndings(OpenSpec24History.ReadAllText(Path.Combine(root, path))));
        }
        row.GetProperty("stage").GetString().Should().Be("ContractApprovedCanonicalPrepared");
        var process = row.GetProperty("processApproval").GetString()!;
        var contract = row.GetProperty("contractApproval").GetString()!;
        VerifyVerdict(process, row.GetProperty("processCheckpoint").GetString()!, "process", "processVerdictSha256");
        VerifyVerdict(contract, process, "contract", "contractVerdictSha256");
        var ancestry = RunGit(root, "merge-base", "--is-ancestor", contract, "HEAD");
        ancestry.ExitCode.Should().Be(0, "the exact contract approval must be in the synchronization's ancestry");

        void VerifyVerdict(string commit, string parent, string kind, string shaField)
        {
            var actualParent = RunGit(root, "rev-parse", commit + "^");
            actualParent.ExitCode.Should().Be(0);
            actualParent.StandardOutput.Trim().Should().Be(parent);
            var path = ShutdownStartReservationArtifacts + kind + "-independent-review-verdict-2026-11-15.md";
            var changed = RunGit(root, "diff-tree", "--no-commit-id", "--name-only", "-r", commit);
            changed.ExitCode.Should().Be(0);
            changed.StandardOutput.Trim().Should().Be(path);
            var bytes = ReadGitBlob(root, commit, path);
            Sha256(bytes).Should().Be(row.GetProperty(shaField).GetString());
            bytes.Should().Equal(File.ReadAllBytes(Path.Combine(root, path)));
            Encoding.UTF8.GetString(bytes).Should().Contain("APPROVE");
        }
    }

    private static IReadOnlyDictionary<string, IReadOnlyDictionary<string, CanonicalRequirement>>
        BeforeShutdownStartReservationSync(
            string root, IReadOnlyDictionary<string, IReadOnlyDictionary<string, CanonicalRequirement>> current)
    {
        const string path = "openspec/specs/" + ShutdownStartReservationCapability + "/spec.md";
        var prior = BeforeShutdownStartReservationSync(root, path,
            NormalizeLineEndings(OpenSpec24History.ReadAllText(Path.Combine(root, path))));
        var requirements = new Dictionary<string, CanonicalRequirement>(current[ShutdownStartReservationCapability], StringComparer.Ordinal);
        var historical = ReadRequirementBlocks(prior.Split('\n'), path, false)
            .Single(item => item.Requirement == ShutdownStartReservationRequirement);
        requirements[historical.Requirement] = new CanonicalRequirement(historical.Requirement, historical.Block);
        return new Dictionary<string, IReadOnlyDictionary<string, CanonicalRequirement>>(current, StringComparer.Ordinal)
        {
            [ShutdownStartReservationCapability] = requirements
        };
    }

    private static DeltaRequirement ValidateShutdownStartReservations(
        string root,
        IReadOnlyDictionary<string, IReadOnlyDictionary<string, CanonicalRequirement>> canonicalRequirements,
        IReadOnlyCollection<DeltaRequirement> activeRequirements)
    {
        var registryBytes = File.ReadAllBytes(Path.Combine(root,
            ShutdownStartReservationArtifacts + "proposed-successor-2026-11-15.json"));
        Sha256(registryBytes).Should().Be("13ad3946d5fa0867bb52f5ac73d9cf90dd6d3fbabf705f329f10d4fc3cb62f29",
            "only the exact proposed registration is admitted");
        using var registry = JsonDocument.Parse(registryBytes);
        var row = registry.RootElement;
        row.GetProperty("stage").GetString().Should().Be(ProposedPostGateStage);
        row.GetProperty("change").GetString().Should().Be(ShutdownStartReservationChange);
        row.GetProperty("capability").GetString().Should().Be(ShutdownStartReservationCapability);
        row.GetProperty("requirement").GetString().Should().Be(ShutdownStartReservationRequirement);
        var candidate = activeRequirements.Single(item => item.Change == ShutdownStartReservationChange);
        candidate.Capability.Should().Be(ShutdownStartReservationCapability);
        candidate.Requirement.Should().Be(ShutdownStartReservationRequirement);
        candidate.CapabilityKind.Should().Be(CapabilityKind.Modified);
        candidate.Operation.ToString().ToUpperInvariant().Should().Be(row.GetProperty("successorOperation").GetString());
        Sha256(candidate.Block).Should().Be(row.GetProperty("successorSha256").GetString());
        var owners = activeRequirements.Where(item =>
            item.Capability == candidate.Capability && item.Requirement == candidate.Requirement);
        owners.Select(item => item.Change).Should().BeEquivalentTo(
            row.GetProperty("predecessors").EnumerateArray().Select(item => item.GetString()!).Append(candidate.Change));
        ValidateShutdownStartReservationApprovals(root);
        var prior = BeforeShutdownStartReservationSync(root, canonicalRequirements);
        Sha256(prior[candidate.Capability][candidate.Requirement].Block).Should().Be(row.GetProperty("canonicalSha256").GetString());
        ClassifyProvenance(canonicalRequirements, candidate).State.Should().Be(ProvenanceState.Synchronized);
        var task = ValidateTaskReference(root, new PostGateTaskReference(candidate.Change,
            row.GetProperty("canonicalSyncTask").GetString()!, CompleteTaskState));
        task.Should().Contain($"`{candidate.Capability}` (0)");
        Sha256(NormalizeLineEndings(File.ReadAllText(Path.Combine(root,
            ShutdownStartReservationArtifacts + "contract-review-text.md"))))
            .Should().Be(row.GetProperty("numberedReviewTextSha256").GetString());
        return candidate;
    }

    private static IReadOnlyDictionary<string, IReadOnlyDictionary<string, CanonicalRequirement>>
        PriorApprovedEphemeralFailureSettlementBlocks(
            string root, IReadOnlyDictionary<string, IReadOnlyDictionary<string, CanonicalRequirement>> canonical)
    {
        using var document = ReadEphemeralFailureSettlementRegistry(root);
        var result = canonical.ToDictionary(item => item.Key,
            item => (IReadOnlyDictionary<string, CanonicalRequirement>)new Dictionary<string, CanonicalRequirement>(item.Value), StringComparer.Ordinal);
        foreach (var row in document.RootElement.GetProperty("proposedSuccessors").EnumerateArray())
        {
            var capability = row.GetProperty("capability").GetString()!;
            var requirement = row.GetProperty("requirement").GetString()!;
            var historical = row.GetProperty("historicalCanonicalBlock").GetString()!;
            Sha256(historical).Should().Be(row.GetProperty("historicalCanonicalBlockSha256").GetString());
            var copy = new Dictionary<string, CanonicalRequirement>(result[capability], StringComparer.Ordinal)
            { [requirement] = new(requirement, historical) };
            result[capability] = copy;
        }
        return result;
    }

    private static HashSet<string> ValidateProposedDagRunSuccessors(
        string root,
        IReadOnlyDictionary<string, IReadOnlyDictionary<string, CanonicalRequirement>> canonicalRequirements,
        IReadOnlyCollection<DeltaRequirement> activeRequirements,
        PostGateAmendmentCheckpoint checkpoint)
    {
        checkpoint.ProposedDagRunSuccessors.Should().Equal(ExactProposedDagRunSuccessors,
            "only four source-pinned proposed DAG run successors may coexist with their exact predecessors");
        // This approval establishes only the child-protocol prerequisite, not the run contract.
        ValidateDagApprovalEvidence(root,
            "1d9672a51ed6f2770dcf7023d13a915a9b135571",
            "095bbfd1a6b559f8f1be47fb8d4bcd4749d40854",
            "docs/review/developer-facing-interface-section-08-task-8-4-durable-dag-bridge-contract-br-remediation-independent-review-verdict-2026-10-04.md",
            "2fe0cac10719ab0aa9e6321461fb4b9cb5d63504a0436585dc66f51b32375557", "8.4");
        var childTree = RunGit(root, "rev-parse", "1d9672a51ed6f2770dcf7023d13a915a9b135571^{tree}");
        childTree.ExitCode.Should().Be(0);
        childTree.StandardOutput.Trim().Should().Be("4b83f4d9a5cf2ecaf8d3dc2e60b6e1c56e6c02e2");
        ValidateTaskReference(root, new PostGateTaskReference(DagRunChange, "0.1", CompleteTaskState));
        ValidateTaskReference(root, new PostGateTaskReference(DagRunChange, "0.2", CompleteTaskState));
        ValidateTaskReference(root, new PostGateTaskReference(DagRunChange, "1.1", CompleteTaskState));
        ValidateDagApprovalEvidence(root,
            "b55056c0d9136f509296167ae5984881e7b5de97",
            "e99f338d9319b9af5459f5685c69585493773d7c",
            "docs/review/developer-facing-interface-section-08-task-8-4-dag-run-successor-process-independent-review-verdict-2026-10-04.md",
            "f54a6ba50a1ea1ce0d18d2f904a388a1ab91145d7ea59f65da1fb89acc70370c", "0.1");
        ValidateDagRunContractPlanning(root);
        ValidateApprovedDagRunTransition(root, checkpoint);
        ValidateTaskReference(root, new PostGateTaskReference(DagRunChange, "1.2", CompleteTaskState));
        ValidateTaskReference(root, new PostGateTaskReference(DagRunChange, "1.3", CompleteTaskState));
        ValidateTaskReference(root, new PostGateTaskReference(DagRunChange, "1.4", CompleteTaskState));
        // The activation already landed; reopening 1.4 is no longer permitted.
        ValidateDagSourceSliceApprovals(root);
        ValidateTaskReference(root, new PostGateTaskReference(DagRunChange, "2.4", CompleteTaskState));
        foreach (var task in DagSourceCloseoutTasks)
            ValidateTaskReference(root, new PostGateTaskReference(DagRunChange, task, CompleteTaskState));
        var sourceCloseout = RequireNonEmptyFile(root, DagSourceCloseoutArtifact, "compiled DAG source evidence");
        Sha256(NormalizeLineEndings(File.ReadAllText(sourceCloseout))).Should()
            .Be("27dcc4042997f781ccac05e8b6c6cce3e099a29d48f52b9b98df4820220b2482");
        ValidateTaskReference(root, new PostGateTaskReference(DagRunChange, "3.1", CompleteTaskState));
        ValidateDagRunRegistryCompletion(root, checkpoint.DagRunCompleteEvidence);
        var qualification = RequireNonEmptyFile(root, DagRunQualificationArtifact, "final DAG qualification");
        Sha256(NormalizeLineEndings(File.ReadAllText(qualification))).Should()
            .Be("9e3f199a410bca70d26f094e6599b9569c0f2c57fa3704f92c3128f6895605f6");
        foreach (var task in new[] { "8.4", "8.5" })
            ValidateTaskReference(root, new PostGateTaskReference("reshape-developer-facing-interfaces", task, CompleteTaskState));
        var bridgeCloseout = RequireNonEmptyFile(root, DagBridgeCloseoutArtifact, "compiled bridge and progression evidence");
        Sha256(NormalizeLineEndings(File.ReadAllText(bridgeCloseout))).Should()
            .Be("45b8eff62513272516ed8e027098838393e0aae0a763b6fc60d26f792b60f933");

        var keys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var successor in checkpoint.ProposedDagRunSuccessors)
        {
            var key = $"{successor.Capability}\0{successor.Requirement}";
            keys.Add(key).Should().BeTrue("the proposed DAG run keys must be unique");
            var predecessor = ReadResolvedPostGateOwner(root, successor.PredecessorChange,
                successor.Capability, successor.Requirement);
            var proposed = ReadResolvedPostGateOwner(root, successor.Change,
                successor.Capability, successor.Requirement);
            predecessor.Operation.ToString().ToUpperInvariant().Should().Be(successor.PredecessorOperation);
            proposed.Operation.ToString().ToUpperInvariant().Should().Be(successor.SuccessorOperation);
            Sha256(predecessor.Block).Should().Be(successor.PredecessorBlockSha256,
                "the predecessor must remain unchanged while the run contract is only proposed");
            var approved = checkpoint.ApprovedDagRunSuccessors.Single(item =>
                item.Capability == successor.Capability && item.Requirement == successor.Requirement);
            Sha256(proposed.Block).Should().Be(approved.CanonicalBlockSha256,
                "the canonical successor is source-pinned separately from retained Proposed history");
            var historical = ReadRequirementBlocks(NormalizeLineEndings(Encoding.UTF8.GetString(
                    ReadGitBlob(root, checkpoint.ApprovedDagRunEvidence.ReviewedCheckpointCommit,
                        $"openspec/changes/{DagRunChange}/specs/{successor.Capability}/spec.md"))).Split('\n'),
                "RC-3 approved delta", isDelta: true).Single(item => item.Requirement == successor.Requirement);
            Sha256(historical.Block).Should().Be(successor.ProposedBlockSha256,
                "the original RC-3-approved hash remains independently reproducible from its checkpoint");
            var expectedBlock = successor.Capability == "durable-runtime"
                ? historical.Block.Replace("A newly Ready lower ordinal MAY invalidate",
                    "A newly Ready lower ordinal SHALL invalidate", StringComparison.Ordinal)
                : historical.Block;
            proposed.Block.Should().Be(expectedBlock,
                "the only delta refinement since RC-3 is mandatory lower-ordinal discard");
            var canonical = canonicalRequirements[successor.Capability][successor.Requirement];
            canonical.Block.Should().Be(proposed.Block, "atomic synchronization must reproduce the delta exactly");
            ClassifyPostGateProvenance(root, canonicalRequirements, predecessor, checkpoint).State.Should().Be(
                ProvenanceState.SupersededByApprovedSuccessor);
            var actualOwners = activeRequirements
                .Where(item => item.Capability == successor.Capability && item.Requirement == successor.Requirement)
                .Select(item => item.Change).Order(StringComparer.Ordinal).ToArray();
            var expectedOwners = new[] { successor.PredecessorChange, successor.Change }
                .Where(change => Directory.Exists(Path.Combine(root, "openspec", "changes", change)))
                .Order(StringComparer.Ordinal).ToArray();
            actualOwners.Should().Equal(expectedOwners,
                $"DAG run successor '{successor.Requirement}' permits only its two resolved owners");
        }
        return keys;
    }

    private static void RequireDagRunRegistryPresent(string root, PostGateApprovedRunSuccessor[] rows)
    {
        rows.Should().Equal(ExactCompleteDagRunSuccessors,
            "withdrawal requires a separately reviewed registry/source-pin disposition, not deleting rows and owner");
        _ = ResolveChangeRecord(root, DagRunChange);
    }

    private static void ValidateApprovedDagRunTransition(string root, PostGateAmendmentCheckpoint checkpoint)
    {
        RequireDagRunRegistryPresent(root, checkpoint.ApprovedDagRunSuccessors);
        checkpoint.SupersededDagRunPredecessors.Should().Equal(ExactDagRunSupersededPredecessors,
            "only the four hash-matched reshape predecessors may become superseded");
        checkpoint.ApprovedDagRunEvidence.Should().Be(ExactDagRunApprovalEvidence,
            "RC-3 checkpoint/tree/evidence/addendum and withdrawal/archival policies are source-pinned");
        var evidence = checkpoint.ApprovedDagRunEvidence;
        ValidateDagApprovalEvidence(root, evidence.ReviewedCheckpointCommit,
            evidence.ApprovalEvidenceCommit, evidence.ApprovalVerdictPath, evidence.ApprovalVerdictSha256, "1.2");
        var tree = RunGit(root, "rev-parse", $"{evidence.ReviewedCheckpointCommit}^{{tree}}");
        tree.ExitCode.Should().Be(0);
        tree.StandardOutput.Trim().Should().Be(evidence.ReviewedCheckpointTree);
        var addendum = Path.Combine(ResolveChangeRecord(root, DagRunChange), evidence.AddendumRelativePath);
        File.Exists(addendum).Should().BeTrue("the transition addendum must accompany the approved RC-3 packet");
        Sha256(NormalizeLineEndings(File.ReadAllText(addendum))).Should().Be(evidence.AddendumSha256);
    }

    [Fact]
    public void DagRunRegistryTransition_ResolutionWithdrawalAndArchivalFailClosed()
    {
        var temporary = Path.Combine(Path.GetTempPath(), $"orca-dag-registry-{Guid.NewGuid():N}");
        var active = Path.Combine(temporary, "openspec", "changes", DagRunChange);
        var archive = Path.Combine(temporary, "openspec", "changes", "archive", $"2026-10-05-{DagRunChange}");
        Directory.CreateDirectory(active);
        try
        {
            ResolveChangeRecord(temporary, DagRunChange).Should().Be(active);
            Directory.CreateDirectory(archive);
            Action duplicate = () => ResolveChangeRecord(temporary, DagRunChange);
            duplicate.Should().Throw<InvalidDataException>().WithMessage("*found 2*");
            Directory.Delete(active);
            ResolveChangeRecord(temporary, DagRunChange).Should().Be(archive);
            RequireDagRunRegistryPresent(temporary, ExactCompleteDagRunSuccessors);
            Action staleStage = () => RequireDagRunRegistryPresent(temporary, ExactApprovedDagRunSuccessors);
            staleStage.Should().Throw<Exception>("a completed owner must retain all four Complete rows");
            Action withdrawnRows = () => RequireDagRunRegistryPresent(temporary, []);
            withdrawnRows.Should().Throw<Exception>("withdrawal may not silently drop the exact registry");
            Directory.Delete(archive);
            Action withdrawnOwner = () => RequireDagRunRegistryPresent(temporary, ExactCompleteDagRunSuccessors);
            withdrawnOwner.Should().Throw<InvalidDataException>().WithMessage("*found 0*");
            var undated = Path.Combine(temporary, "openspec", "changes", "archive", $"undated-{DagRunChange}");
            Directory.CreateDirectory(undated);
            Action invalidArchive = () => ResolveChangeRecord(temporary, DagRunChange);
            invalidArchive.Should().Throw<InvalidDataException>().WithMessage("*found 0*");
        }
        finally
        {
            Directory.Delete(temporary, recursive: true);
        }
    }

    private static void ValidateDagRunRegistryCompletion(string root, PostGateDagRunCompleteEvidence evidence)
    {
        evidence.Should().Be(ExactDagRunCompleteEvidence);
        var tree = RunGit(root, "rev-parse", $"{evidence.CheckpointCommit}^{{tree}}");
        tree.ExitCode.Should().Be(0);
        tree.StandardOutput.Trim().Should().Be(evidence.CheckpointTree);
        ValidateDagApprovalEvidence(root, evidence.CheckpointCommit, evidence.ApprovalEvidenceCommit,
            evidence.ApprovalVerdictPath, evidence.ApprovalVerdictSha256, "3.1");
        RunGit(root, "merge-base", "--is-ancestor", evidence.ApprovalEvidenceCommit, "HEAD").ExitCode.Should().Be(0);
        var qualificationBytes = ReadGitBlob(root, evidence.CheckpointCommit, DagRunQualificationArtifact);
        NormalizeLineEndings(Encoding.UTF8.GetString(qualificationBytes)).Should().Be(
            NormalizeLineEndings(File.ReadAllText(Path.Combine(root, DagRunQualificationArtifact))));

        var tasks = NormalizeLineEndings(File.ReadAllText(Path.Combine(ResolveChangeRecord(root, DagRunChange), "tasks.md")));
        var activated = tasks.Split('\n').Contains("- [x] " + DagRunFinalTaskText, StringComparer.Ordinal);
        ValidateTaskReference(root, new PostGateTaskReference(DagRunChange, "3.2",
            activated ? CompleteTaskState : OpenTaskState));
        if (activated)
            ValidateDagRunRegistryActivation(root, evidence);
    }

    private static void ValidateDagRunRegistryActivation(string root, PostGateDagRunCompleteEvidence evidence)
    {
        var history = RunGit(root, "log", "--format=%H", "--diff-filter=A", "HEAD", "--", DagRunRegistryVerdictPath);
        history.ExitCode.Should().Be(0);
        var additions = history.StandardOutput.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        additions.Should().ContainSingle("registry activation follows one committed final verdict");
        var verdict = additions[0];
        var parents = RunGit(root, "rev-list", "--parents", "-n", "1", verdict);
        parents.ExitCode.Should().Be(0);
        var commits = parents.StandardOutput.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        commits.Should().HaveCount(2, "the registry verdict has one reviewed parent");
        var checkpoint = commits[1];
        var change = RunGit(root, "diff-tree", "--no-commit-id", "--name-only", "-r", verdict);
        change.ExitCode.Should().Be(0);
        NormalizeLineEndings(change.StandardOutput).Trim().Should().Be(DagRunRegistryVerdictPath);

        var bytes = ReadGitBlob(root, verdict, DagRunRegistryVerdictPath);
        ValidateDagApprovalEvidence(root, checkpoint, verdict, DagRunRegistryVerdictPath, Sha256(bytes), "3.2");
        var tree = RunGit(root, "rev-parse", $"{checkpoint}^{{tree}}");
        tree.ExitCode.Should().Be(0);
        Encoding.UTF8.GetString(bytes).Should().Contain($"Reviewed staged tree `{tree.StandardOutput.Trim()}`");
        RunGit(root, "merge-base", "--is-ancestor", evidence.ApprovalEvidenceCommit, checkpoint)
            .ExitCode.Should().Be(0);

        var options = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
        using var registry = JsonDocument.Parse(ReadGitBlob(root, checkpoint, DagRunRegistryPath));
        registry.RootElement.GetProperty("dagRunCompleteEvidence")
            .Deserialize<PostGateDagRunCompleteEvidence>(options).Should().Be(evidence);
        registry.RootElement.GetProperty("approvedDagRunSuccessors")
            .Deserialize<PostGateApprovedRunSuccessor[]>(options).Should().Equal(ExactCompleteDagRunSuccessors);
        var tasks = NormalizeLineEndings(Encoding.UTF8.GetString(ReadGitBlob(root, checkpoint, DagRunTasks)));
        tasks.Split('\n').Should().Contain("- [ ] " + DagRunFinalTaskText);
    }

    private static void ValidateDagSourceSliceApprovals(string root)
    {
        (string Task, string Checkpoint, string Parent, string Tree, string Evidence, string Path, string Sha256)[] slices =
        [
            ("2.1",
                "c93411e574c4dc8db218c475a81f16bff5df5b85", "89e3b18aed62446583211478f1eb8545e4fb85ed",
                "ac61630f2b4d26365ae824b0bb2dcb35b0ec8b48", "3e1fbdd4e8331fed3a799d90a9105dc64f63f2f4",
                "docs/review/developer-facing-interface-section-08-task-8-4-dag-run-task-2-1-stream-identity-independent-review-verdict-2026-10-14.md",
                "d786d7ca7c00af25c147079d68ccf74875b28878364738c9c06198453c23cb39"),
            ("2.1",
                "f62b0aafd8beeb69aa28efaba0f25413c4970b3b", "0a8e375fbcf5005a2a2f491cf24dfbbd9d64c580",
                "0e5300632b9804f096ac45d119a602b5b9f5b9c7", "602844547539e0e5908d250c2a0d9560fc4b25dc",
                "docs/review/developer-facing-interface-section-08-task-8-4-dag-run-task-2-1-protocol-provider-independent-review-verdict-2026-10-29.md",
                "c971876e87d871f5fce5b48bc685a918f7d2e1dd8b6dd81869068c4bf9d5584b"),
            ("2.2",
                "2fd7a7d789203cb1b780abf5478d0e67c070e7f7", "602844547539e0e5908d250c2a0d9560fc4b25dc",
                "42770df9ad12a5cbeaeefb53ae13ef8e3794da7e", "3dae4aff9e190af2fa4acbc93d3b8aa2d4d1383c",
                "docs/review/developer-facing-interface-section-08-task-8-4-dag-run-task-2-2-pumps-and-certification-independent-review-verdict-2026-11-01.md",
                "0107b814d79c36450fe1f2c6b866069114bd59adb7099763269d51a477889b7b"),
            ("2.3",
                "e955f3a4151ac06ea70175549a99cc06adc95b3f", "048c3a6ecd3541f30c57d9f600190e63f6a16d84",
                "463b7e62b7d5bf8c74b80c5a85a02cc36cf93ab2", "bc52d7e674467c744964621cd3883c799669e983",
                "docs/review/developer-facing-interface-section-08-task-8-4-dag-run-task-2-3-bridge-scheduler-independent-review-verdict-2026-11-13.md",
                "0ab955ba8b37f91a0df32e740f6605e6f24de1c89630dec7d46480e884444103"),
            ("2.3",
                "3f6d11bfff257464fb5c1a92966d9683d97a12b4", "bc52d7e674467c744964621cd3883c799669e983",
                "7718e29d638d8b2ace2bc40c6e51e0b94577b20c", "da1a4729ea2cdb9474eb219eb507760574f83dcb",
                "docs/review/developer-facing-interface-section-08-task-8-4-dag-run-task-2-3-review-followups-independent-review-verdict-2026-11-15.md",
                "953c02bd07e17ea0b378cba8a001306a9a23d53efd9f73de2f2e07f797f2a946"),
        ];
        foreach (var slice in slices)
        {
            var checkpoint = RunGit(root, "rev-list", "--parents", "-n", "1", slice.Checkpoint);
            checkpoint.ExitCode.Should().Be(0);
            checkpoint.StandardOutput.Trim().Should().Be($"{slice.Checkpoint} {slice.Parent}");
            var tree = RunGit(root, "rev-parse", $"{slice.Checkpoint}^{{tree}}");
            tree.ExitCode.Should().Be(0);
            tree.StandardOutput.Trim().Should().Be(slice.Tree, "the source slice must be the reviewed tree");
            ValidateDagApprovalEvidence(root, slice.Checkpoint, slice.Evidence, slice.Path, slice.Sha256, slice.Task);
            RunGit(root, "merge-base", "--is-ancestor", slice.Evidence, "HEAD").ExitCode.Should().Be(0,
                "checkpointed source approval must be part of the current history, not an unrelated object");
        }
    }

    private static string BeforeDagRunTaskCloseout(string text, string task, string evidenceLink)
    {
        var rows = Regex.Matches(text, $@"(?m)^- \[x\] {Regex.Escape(task)} .+$");
        rows.Should().ContainSingle();
        var row = rows[0];
        row.Value.Should().EndWith(evidenceLink);
        return text.Remove(row.Index, row.Length)
            .Insert(row.Index, "- [ ]" + row.Value[5..^evidenceLink.Length]);
    }

    private static void ValidateDagRunContractPlanning(string root)
    {
        RejectedDagRunContractArtifactPins.Should().HaveCount(11);
        foreach (var (path, hash) in RejectedDagRunContractArtifactPins)
        {
            Sha256(NormalizeLineEndings(File.ReadAllText(RequireNonEmptyFile(root, path, "rejected DAG run contract history"))))
                .Should().Be(hash, $"rejected planning evidence {path} must remain byte-exact after supersession");
        }
        DagRunContractPlanningPins.Should().HaveCount(10);
        foreach (var (path, hash) in DagRunContractPlanningPins)
        {
            var text = NormalizeLineEndings(File.ReadAllText(RequireNonEmptyFile(root, path, "DAG run contract planning")));
            if (path == DagRunTasks)
            {
                foreach (var task in DagSourceCloseoutTasks)
                    text = BeforeDagRunTaskCloseout(text, task, DagSourceCloseoutLink);
                text = BeforeDagRunTaskCloseout(text, "3.1", DagRunQualificationLink);
                text = text.Replace("- [x] " + DagRunFinalTaskText, "- [ ] " + DagRunFinalTaskText, StringComparison.Ordinal);
            }
            Sha256(text).Should().Be(hash, $"whole planning decision {path}, including activated task 1.4, must remain review-bound");
        }
        DagRunDocumentDispositionPins.Should().HaveCount(16);
        foreach (var (path, hash) in DagRunDocumentDispositionPins)
        {
            var text = NormalizeLineEndings(File.ReadAllText(RequireNonEmptyFile(root, path, "DAG run document status disposition")));
            var block = Regex.Matches(text, @"<!-- dag-run-contract-proposal:start -->[\s\S]*?<!-- dag-run-contract-proposal:end -->");
            block.Should().ContainSingle($"{path} must retain one explicitly scoped run contract disposition");
            Sha256(block[0].Value).Should().Be(hash, $"{path} implementation status and exact bridge ownership must stay pinned after checkpoint");
        }
    }

    private static void ValidateProposedRuntimeViewSuccessors(
        string root,
        IReadOnlyDictionary<string, IReadOnlyDictionary<string, CanonicalRequirement>> canonicalRequirements,
        IReadOnlyCollection<DeltaRequirement> activeRequirements,
        PostGateAmendmentCheckpoint checkpoint)
    {
        checkpoint.ProposedRuntimeViewSuccessors.Should().Equal(ExactProposedRuntimeViewSuccessors,
            "the proposed rows are retained as immutable process history");
        checkpoint.ApprovedRuntimeViewRequirementSuccessors.Should().Equal(ExactApprovedRuntimeViewSuccessors);
        checkpoint.SupersededRuntimeViewPredecessors.Should().Equal(ExactRuntimeViewSupersededPredecessors,
            "only four exact old blocks may be superseded by the two runtime-view requirements");
        checkpoint.ApprovedRuntimeViewEvidence.Should().Be(ExactRuntimeViewApprovalEvidence);
        checkpoint.HistoricalRuntimeViewContractArtifacts.Should().Equal(ExactHistoricalRuntimeViewContracts);
        foreach (var artifact in checkpoint.HistoricalRuntimeViewContractArtifacts)
        {
            var path = Path.Combine(ResolveChangeRecord(root, artifact.Change),
                artifact.RelativePath.Replace('/', Path.DirectorySeparatorChar));
            File.Exists(path).Should().BeTrue("a permanent historical contract must remain available");
            Sha256(NormalizeLineEndings(File.ReadAllText(path))).Should().Be(artifact.NormalizedSha256);
        }
        Sha256(NormalizeLineEndings(File.ReadAllText(RequireNonEmptyFile(root,
            RuntimeViewAtomicTransitionArtifact, "atomic runtime-view transition"))))
            .Should().Be(RuntimeViewAtomicTransitionSha256);
        var runtimeOwner = canonicalRequirements["durable-runtime"];
        Sha256(runtimeOwner["Durable DAG progression is runtime owned"].Block).Should().Be("81fe1db4624403098328534bb4903b4bf8df5c99d382783ce567077414a83904",
            "the later approved DAG run successor replaces the historical runtime-view dependency");
        var authoringOwner = ReadCanonicalRequirements(root, Path.Combine(root, "openspec", "specs", "workflow-authoring", "spec.md"));
        Sha256(authoringOwner["Built definitions are immutable"].Block).Should().Be("d1a5dc99ac3f9c8b2ecf9285d3ff7df0bcb3a547240b4c6b0d2621243b37a240");
        var evidence = checkpoint.ApprovedRuntimeViewEvidence;
        ValidateDagApprovalEvidence(root, evidence.ReviewedCheckpointCommit, evidence.ApprovalEvidenceCommit,
            evidence.ApprovalVerdictPath, evidence.ApprovalVerdictSha256, evidence.ApprovalTask);
        var reviewedTree = RunGit(root, "rev-parse", $"{evidence.ReviewedCheckpointCommit}^{{tree}}");
        reviewedTree.ExitCode.Should().Be(0);
        reviewedTree.StandardOutput.Trim().Should().Be("5c9d63fe0b30ea4465054ac01c986a8b80707e62");
        ValidateDagApprovalEvidence(root,
            "dc8095c5536316cb772c985641e45179fa3c93b5",
            "0f4fafa3c3b3acfdb2c39227bba53f094782bd13",
            "docs/review/developer-facing-interface-section-08-task-8-3-runtime-view-successor-process-independent-review-verdict-2026-09-30.md",
            "bc72cd0eca94e77a1c09744e18aea6bb0133cfe5429ddf5a50fdfb4e0c70cd4c", "0.1");
        foreach (var task in new[] { "0.1", "0.2", "1.1", "1.2", "1.3", "1.4", "2.1", "2.2", "2.3" })
            ValidateTaskReference(root, new PostGateTaskReference(RuntimeViewChange, task, CompleteTaskState));
        // The source candidate requires the actual atomic-transition approval, not a checkbox.
        ValidateDagApprovalEvidence(root,
            "a0da21ba9597e3864a3d4134120fbb0138417bd7",
            "6c8bcd02bf6c747800c17dbc27afce53d24efbc1",
            "docs/review/developer-facing-interface-section-08-task-8-3-runtime-view-atomic-canonical-transition-independent-review-verdict-2026-10-03.md",
            "cce8c5195f559f1624a002ef4870c32ccdb445163aec9f552dcbfc5245de7e35", "1.4");
        var atomicTree = RunGit(root, "rev-parse", "a0da21ba9597e3864a3d4134120fbb0138417bd7^{tree}");
        atomicTree.ExitCode.Should().Be(0);
        atomicTree.StandardOutput.Trim().Should().Be("572d86f6801e36a0611227386939e4dcbb1ab885");
        ValidateCompletedRuntimeView(root, checkpoint.RuntimeViewCompleteEvidence, checkpoint.RuntimeViewActivationCommit);
        // Task 3.2 includes this closeout review/checkpoint. Leave only its later activation unpinned.
        ValidateDagApprovalEvidence(root,
            "b5fb28e65dbf3fea102ddec1d5fe1cf9d794c659", "dbc3086da206bde20cc8624816e3f45f1d13f9b8",
            "docs/review/developer-facing-interface-section-08-task-8-2-authoring-friend-closeout-independent-review-verdict-2026-09-29.md",
            "221c60c34f1db12c747eb2da20a7107bbe40baba227a9b8e0c223db1e913e531", "3.2");
        ValidateTaskReference(root, new PostGateTaskReference("admit-dag-authoring-friend-boundary", "3.2", CompleteTaskState));
        ValidateRuntimeViewContractProposal(root);
        foreach (var successor in checkpoint.ApprovedRuntimeViewRequirementSuccessors)
        {
            successor.Stage.Should().Be(ApprovedPendingPostGateStage);
            ValidateActivePostGateOwners(root, activeRequirements, successor.Capability, successor.Requirement, checkpoint);
            var current = ReadResolvedPostGateOwner(root, RuntimeViewChange, successor.Capability, successor.Requirement);
            current.Operation.Should().Be(RequirementOperation.Modified);
            Sha256(current.Block).Should().Be(successor.CanonicalBlockSha256);
            ClassifyProvenance(canonicalRequirements, current).State.Should().Be(ProvenanceState.Synchronized);
        }
    }

    private static DeltaRequirement ReadResolvedPostGateOwner(
        string root, string change, string capability, string heading)
    {
        var record = ResolveChangeRecord(root, change);
        var declared = ReadDeclaredCapabilities(root, Path.Combine(record, "proposal.md"))
            .Single(item => item.Name == capability);
        return ReadDeltaRequirements(root, change, capability, declared.Kind,
                Path.Combine(record, "specs", capability, "spec.md"))
            .Single(item => item.Requirement == heading);
    }

    private static void ValidateActivePostGateOwners(
        string root, IReadOnlyCollection<DeltaRequirement> active, string capability, string heading,
        PostGateAmendmentCheckpoint checkpoint)
    {
        string[] chain = ["reshape-developer-facing-interfaces", "admit-dag-authoring-friend-boundary", RuntimeViewChange];
        var facadeSuccessor = checkpoint.ProposedDagFacadeSeamSuccessors.SingleOrDefault(item =>
            item.Capability == capability && item.Requirement == heading);
        if (facadeSuccessor is not null)
        {
            facadeSuccessor.Should().Be(ExactProposedDagFacadeSeamSuccessors.Single(item =>
                item.Capability == capability && item.Requirement == heading));
            facadeSuccessor.Stage.Should().Be(CompletePostGateStage);
            facadeSuccessor.PredecessorChange.Should().Be(RuntimeViewChange);
            chain = [.. chain, DagFacadeSeamChange];
        }
        ValidateResolvedPostGateOwnerChain(root, active, capability, heading, chain);
    }

    private static void ValidateResolvedPostGateOwnerChain(
        string root, IReadOnlyCollection<DeltaRequirement> active, string capability, string heading, string[] chain)
    {
        foreach (var change in chain) _ = ReadResolvedPostGateOwner(root, change, capability, heading);
        var expectedActive = chain.Where(change => Directory.Exists(Path.Combine(root, "openspec", "changes", change)))
            .Order(StringComparer.Ordinal);
        active.Where(item => item.Capability == capability && item.Requirement == heading)
            .Select(item => item.Change).Order(StringComparer.Ordinal).Should().Equal(expectedActive,
                "only the exact chain may own this heading, whether predecessors are active or dated archived");
    }

    private static void ValidateCompletedRuntimeView(string root, PostGateCompleteEvidence evidence, string activation)
    {
        evidence.Should().BeEquivalentTo(ExactRuntimeViewCompleteEvidence,
            options => options.WithStrictOrdering(),
            "runtime-view Complete must bind the exact independently reviewed source, not the contract alone");
        evidence.Stage.Should().Be(CompletePostGateStage);
        evidence.ImplementationTasks.Should().HaveCount(evidence.ImplementationTaskCount);
        foreach (var task in evidence.ImplementationTasks.Append("3.1"))
            ValidateTaskReference(root, new PostGateTaskReference(RuntimeViewChange, task, CompleteTaskState));
        ValidateDagApprovalEvidence(root, evidence.ReviewedCheckpointCommit, evidence.ApprovalEvidenceCommit,
            evidence.ApprovalVerdictPath, evidence.ApprovalVerdictSha256, "2.4");
        var tree = RunGit(root, "show", "-s", "--format=%T", evidence.ReviewedCheckpointCommit);
        tree.ExitCode.Should().Be(0);
        tree.StandardOutput.Trim().Should().Be(evidence.ReviewedCheckpointTree);
        foreach (var (path, hash) in new[]
                 {
                     (evidence.RefreezeManifestPath, evidence.RefreezeManifestSha256),
                     (evidence.ReviewRequestPath, evidence.ReviewRequestSha256)
                 })
        {
            var bytes = File.ReadAllBytes(RequireNonEmptyFile(root, path, "runtime-view source review packet"));
            Sha256(bytes).Should().Be(hash);
            ReadGitBlob(root, evidence.ReviewedCheckpointCommit, path).Should().Equal(bytes);
        }
        foreach (var path in evidence.ExecutableEvidencePaths)
        {
            RequireNonEmptyFile(root, path, "runtime-view executable evidence");
            ReadGitBlob(root, evidence.ReviewedCheckpointCommit, path).Should().NotBeEmpty();
        }
        const string runtimeViewSource = "src/OrcaCore.Dag/DagRuntimeView.cs";
        File.ReadAllBytes(RequireNonEmptyFile(root, runtimeViewSource, "shipped runtime view"))
            .Should().Equal(ReadGitBlob(root, evidence.ReviewedCheckpointCommit, runtimeViewSource),
                "the original executable-evidence list is preserved, and the actual runtime view is pinned independently");
        activation.Should().Be(RuntimeViewSourceActivationCommit);
        var parents = RunGit(root, "rev-list", "--parents", "-n", "1", activation);
        parents.ExitCode.Should().Be(0);
        parents.StandardOutput.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Should().Equal(activation, evidence.ApprovalEvidenceCommit);
        var ledgerPath = $"openspec/changes/{RuntimeViewChange}/tasks.md";
        var changed = RunGit(root, "diff-tree", "--no-commit-id", "--name-only", "-r", activation);
        changed.ExitCode.Should().Be(0);
        changed.StandardOutput.Trim().Should().Be(ledgerPath);
        var before = Encoding.UTF8.GetString(ReadGitBlob(root, evidence.ApprovalEvidenceCommit, ledgerPath));
        var after = Encoding.UTF8.GetString(ReadGitBlob(root, activation, ledgerPath));
        before = NormalizeLineEndings(before);
        after = NormalizeLineEndings(after);
        Regex.Matches(before, @"(?m)^- \[ \] 2\.4 .+$").Should().ContainSingle();
        after.Should().Be(Regex.Replace(before, @"(?m)^- \[ \] 2\.4 ", "- [x] 2.4 "),
            "source activation must change exactly the 2.4 review checkbox and no documentation");
        var artifactPath = Path.Combine(ResolveChangeRecord(root, RuntimeViewChange),
            "artifacts", "task-3-2-runtime-view-closeout-2026-10-04.md");
        File.Exists(artifactPath).Should().BeTrue();
        Sha256(NormalizeLineEndings(File.ReadAllText(artifactPath))).Should().Be(RuntimeViewCloseoutSha256,
            "the source closeout scope, bridge obligations and non-blocking dispositions are permanent");
    }

    private static void ValidateRuntimeViewContractProposal(string root)
    {
        var supersededContract = NormalizeLineEndings(File.ReadAllText(
            RequireNonEmptyFile(root, $"openspec/changes/{RuntimeViewChange}/artifacts/task-1-1-runtime-view-contract-2026-10-02.md",
                "permanent superseded rejected runtime-view contract")));
        Sha256(supersededContract).Should().Be("5527189563e0f39eccbb9e56bc902d2e1e4cc9e2695e0db929cc5e4b03a7dc12",
            "the superseded rejected contract must remain byte-exact after approval and archival");
        var artifact = NormalizeLineEndings(File.ReadAllText(
            RequireNonEmptyFile(root, RuntimeViewContractArtifact, "proposed runtime-view contract")));
        Sha256(artifact).Should().Be(RuntimeViewContractArtifactSha256,
            "the exact proposed signatures, null policy and full disposition must stay review-bound");
        var matrix = NormalizeLineEndings(File.ReadAllText(
            RequireNonEmptyFile(root, "docs/specs/17-selected-mode-capability-matrix.md",
                "proposed numbered runtime-view contract")));
        var numbered = Regex.Matches(matrix,
            @"<!-- runtime-view-contract:start -->\n[\s\S]*?<!-- runtime-view-contract:end -->");
        numbered.Should().ContainSingle("the complete proposed contract belongs in typed DAG planning");
        var dagSection = matrix.IndexOf("### 17.2.6 Typed DAG planning", StringComparison.Ordinal);
        dagSection.Should().BeGreaterThanOrEqualTo(0);
        var dagBodyStart = matrix.IndexOf('\n', dagSection) + 1;
        var followingHeading = Regex.Match(matrix[dagBodyStart..], @"(?m)^#{2,3} 17\.");
        var nextSection = followingHeading.Success ? dagBodyStart + followingHeading.Index : matrix.Length;
        numbered[0].Index.Should().BeGreaterThan(dagSection);
        (numbered[0].Index + numbered[0].Length).Should().BeLessThan(nextSection);
        Sha256(numbered[0].Value).Should().Be(RuntimeViewNumberedProposalSha256,
            "proposal status, signatures, successful-null and failure policy must remain durable after freeze");
        var boundary = Regex.Matches(OpenSpec24History.BeforeOwnership(
                "docs/specs/17-selected-mode-capability-matrix.md", matrix),
            @"Implementation package boundaries use exact type-safe internal friends[\s\S]*?(?=Phase 0 packs)");
        boundary.Should().ContainSingle("doc 17 section 17.5 explicitly disposes of both friend grants");
        Sha256(boundary[0].Value.TrimEnd()).Should().Be(RuntimeViewNumberedBoundarySha256);
        var signatureTexts = new List<string>
        {
            artifact,
            NormalizeLineEndings(File.ReadAllText(
                RequireNonEmptyFile(root, $"openspec/changes/{RuntimeViewChange}/design.md", "runtime-view design"))),
            numbered[0].Value
        };
        foreach (var capability in new[] { "developer-facing-surface", "repository-foundation" })
        {
            signatureTexts.Add(NormalizeLineEndings(OpenSpec24History.ReadAllText(
                RequireNonEmptyFile(root, $"openspec/changes/{RuntimeViewChange}/specs/{capability}/spec.md",
                    "self-contained normative runtime-view signature contract"))));
        }
        foreach (var text in signatureTexts)
        {
            var signature = Regex.Matches(text, @"\x60\x60\x60csharp\n(.*?)\n\x60\x60\x60", RegexOptions.Singleline);
            signature.Should().ContainSingle("every normative owner defines all fifteen exact runtime-view signatures");
            Sha256(signature[0].Groups[1].Value).Should().Be(RuntimeViewSignatureContractSha256);
        }
        var composition = DagFacadeApprovedHistory.PriorDocument(root, "docs/specs/08-requirements-composition.md");
        var compositionBlocks = new List<string>();
        foreach (var heading in new[]
                 { "CP-020 Separate package and dependency direction", "CP-022 Direct-dependency input mapping" })
        {
            var matches = Regex.Matches(composition,
                $@"(?m)^### {Regex.Escape(heading)}\n[\s\S]*?(?=^### |\z)");
            matches.Should().ContainSingle();
            compositionBlocks.Add(matches[0].Value.TrimEnd());
        }
        Sha256(string.Join('\n', compositionBlocks)).Should().Be(RuntimeViewCompositionProposalSha256,
            "CP-020/CP-022 proposal status and exact doc 17 link cannot silently flip after checkpoint");
        var reshape = NormalizeLineEndings(File.ReadAllText(
            RequireNonEmptyFile(root, "openspec/changes/reshape-developer-facing-interfaces/tasks.md",
                "proposed mapping and durable bridge handoff")));
        var handoff = Regex.Matches(reshape, @"(?m)^- \[[ x]\] 8\.[345] .+$")
            .Select(match => match.Value).ToArray();
        handoff.Should().HaveCount(3);
        const string mappingCloseout = " [The independently approved runtime-view closeout](../admit-dag-hosting-runtime-view/artifacts/task-3-2-runtime-view-closeout-2026-10-04.md) binds the compiled mapper and boundary evidence to the reviewed runtime-view source.";
        handoff[0].Should().StartWith("- [x] 8.3 ").And.EndWith(mappingCloseout);
        handoff[0] = "- [ ]" + handoff[0][5..^mappingCloseout.Length];
        for (var index = 1; index < handoff.Length; index++)
        {
            handoff[index].Should().StartWith($"- [x] 8.{index + 3} ").And.EndWith(DagBridgeCloseoutLink);
            handoff[index] = "- [ ]" + handoff[index][5..^DagBridgeCloseoutLink.Length];
        }
        Sha256(string.Join('\n', handoff)).Should().Be(RuntimeViewReshapeHandoffSha256,
            "the reviewed mapping and codec handoff must survive each exact closeout");
    }

    private static void ValidateCompletedDagFriend(string root, PostGateCompleteEvidence evidence)
    {
        evidence.Should().BeEquivalentTo(ExactDagFriendCompleteEvidence,
            options => options.WithStrictOrdering(),
            "the Complete transition must retain the exact reviewed Task 8.2 implementation and evidence");
        evidence.Stage.Should().Be(CompletePostGateStage);
        evidence.ImplementationTasks.Should().HaveCount(evidence.ImplementationTaskCount);
        var artifact = NormalizeLineEndings(File.ReadAllText(
            RequireNonEmptyFile(root, DagFriendCloseoutArtifact, "permanent DAG friend closeout")));
        Sha256(artifact).Should().Be(DagFriendCloseoutArtifactSha256,
            "the permanent closeout decision must remain pinned after refreeze");
        const string change = "admit-dag-authoring-friend-boundary";
        foreach (var task in evidence.ImplementationTasks)
        {
            ValidateTaskReference(root, new PostGateTaskReference(change, task, CompleteTaskState));
        }
        ValidateTaskReference(root, new PostGateTaskReference(change, "3.1", CompleteTaskState));
        ValidateTaskReference(root, new PostGateTaskReference(
            "reshape-developer-facing-interfaces", "8.2", CompleteTaskState));
        ValidateDagApprovalEvidence(root, evidence.ReviewedCheckpointCommit,
            evidence.ApprovalEvidenceCommit, evidence.ApprovalVerdictPath,
            evidence.ApprovalVerdictSha256, "8.2");

        var tree = RunGit(root, "show", "-s", "--format=%T", evidence.ReviewedCheckpointCommit);
        tree.ExitCode.Should().Be(0);
        tree.StandardOutput.Trim().Should().Be(evidence.ReviewedCheckpointTree);
        foreach (var (path, hash) in new[]
                 {
                     (evidence.RefreezeManifestPath, evidence.RefreezeManifestSha256),
                     (evidence.ReviewRequestPath, evidence.ReviewRequestSha256)
                 })
        {
            var bytes = File.ReadAllBytes(RequireNonEmptyFile(root, path, "DAG source refreeze evidence"));
            Sha256(bytes).Should().Be(hash);
            ReadGitBlob(root, evidence.ReviewedCheckpointCommit, path).Should().Equal(bytes,
                "the completed source record must bind the immutable packet in its reviewed checkpoint");
        }
        foreach (var path in evidence.ExecutableEvidencePaths)
        {
            RequireNonEmptyFile(root, path, "DAG friend executable evidence");
            ReadGitBlob(root, evidence.ReviewedCheckpointCommit, path).Should().NotBeEmpty();
        }
    }

    private static void ValidateDagApprovalEvidence(string root, string checkpoint, string commit,
        string path, string hash, string task)
    {
        var bytes = File.ReadAllBytes(RequireNonEmptyFile(root, path, "DAG independent approval verdict"));
        Sha256(bytes).Should().Be(hash);
        RequireApprovalEvidence(root, path, task);
        var text = NormalizeLineEndings(Encoding.UTF8.GetString(bytes)).TrimEnd();
        var verdicts = Regex.Matches(text, @"(?m)^\*\*Verdict:\*\* \*\*APPROVE\*\*$");
        verdicts.Should().ContainSingle("DAG approval must have one terminal approving verdict line");
        (verdicts[0].Index + verdicts[0].Length).Should().Be(text.Length,
            "the approving verdict must be the final nonblank line");
        ReadGitBlob(root, commit, path).Should().Equal(bytes);
        var parents = RunGit(root, "rev-list", "--parents", "-n", "1", commit);
        parents.ExitCode.Should().Be(0);
        NormalizeLineEndings(parents.StandardOutput)
            .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
            .Should().Equal([commit, checkpoint],
                "DAG evidence must be a single-parent direct child of the reviewed checkpoint");
        var addition = RunGit(root, "diff-tree", "--root", "--no-commit-id", "--name-status",
            "-r", "--no-renames", commit, "--", path);
        addition.ExitCode.Should().Be(0);
        NormalizeLineEndings(addition.StandardOutput).Trim().Should().Be($"A\t{path}",
            "the evidence commit must add the verdict, rather than only contain an earlier copy");
    }

    [Fact]
    public void Task53_ReshapeSolelyOwnsFriendTopologyAndDurableGovernanceAggregate()
    {
        const string expectedOwner = "reshape-developer-facing-interfaces";
        (string Capability, string Requirement, RequirementOperation Operation)[] targets =
        [
            (
                "repository-foundation",
                "Dependency direction remains one-way",
                RequirementOperation.Modified),
            (
                "durable-runtime",
                "Durable resource governance is one serialized provider aggregate",
                RequirementOperation.Added)
        ];

        var root = FixtureDefinitions.RepositoryRoot();
        var requirements = ReadTask53ActiveDeltaRequirements(root);
        var checkpoint = FixtureDefinitions.Read<PostGateAmendmentCheckpoint>(
            "tests/OrcaCore.DeveloperSurface.Guards/Fixtures/post-gate-amendment-path.json");
        checkpoint.ProposedDagFacadeSeamSuccessors.Should().Equal(ExactProposedDagFacadeSeamSuccessors);
        var proposedSuccessors = checkpoint.ProposedRequirementSuccessors;
        proposedSuccessors.Should().Equal(ExactProposedDagSuccessors);
        foreach (var target in targets)
        {
            var owners = requirements
                .Where(requirement =>
                    requirement.Capability == target.Capability &&
                    requirement.Requirement == target.Requirement)
                .ToArray();
            var proposedSuccessor = proposedSuccessors.SingleOrDefault(successor =>
                successor.Capability == target.Capability &&
                successor.Requirement == target.Requirement);
            if (target.Capability == "durable-runtime")
            {
                ValidateResolvedPostGateOwnerChain(root, requirements, target.Capability, target.Requirement,
                    [expectedOwner, RecoveryChange]);
            }
            else if (proposedSuccessor is null)
            {
                owners.Select(item => item.Change).Should().Equal(
                    Directory.Exists(Path.Combine(root, "openspec", "changes", expectedOwner))
                        ? new[] { expectedOwner }
                        : Array.Empty<string>());
            }
            else
            {
                ValidateActivePostGateOwners(root, requirements, target.Capability, target.Requirement, checkpoint);
            }
            var owner = ReadResolvedPostGateOwner(root, expectedOwner, target.Capability, target.Requirement);
            owner.Change.Should().Be(
                expectedOwner,
                "reshape remains the approved predecessor owner of {0} :: {1}",
                target.Capability,
                target.Requirement);
            owner.Operation.Should().Be(
                target.Operation,
                "Task 5.3 must retain each aggregate's approved delta disposition");
            if (proposedSuccessor is not null)
            {
                var successorOwner = ReadResolvedPostGateOwner(root, proposedSuccessor.Change,
                    target.Capability, target.Requirement);
                successorOwner.Operation.Should().Be(RequirementOperation.Modified);
                proposedSuccessor.PredecessorChange.Should().Be(expectedOwner);
                proposedSuccessor.Stage.Should().Be(ProposedPostGateStage);
            }

            var ownerBody = RequirementBody(owner.Block);
            var copiedBodies = requirements
                .Where(requirement =>
                    !(requirement.Change == owner.Change &&
                      requirement.Capability == owner.Capability &&
                      requirement.Requirement == owner.Requirement) &&
                    string.Equals(
                        RequirementBody(requirement.Block),
                        ownerBody,
                        StringComparison.Ordinal))
                .Select(requirement =>
                    $"{requirement.Change} :: {requirement.Capability} :: {requirement.Requirement}")
                .Order(StringComparer.Ordinal)
                .ToArray();
            copiedBodies.Should().BeEmpty(
                "byte-identical normative content under another heading or capability is still a competing " +
                "active owner for {0} :: {1}; copies were: {2}",
                target.Capability,
                target.Requirement,
                string.Join(", ", copiedBodies));
        }
    }

    [Fact]
    public void Task61_CoreRuntimeDocumentsAuthoringSessionLifecycleAndExecutableEvidence()
    {
        const string requirementId = "CR-009a";
        const string canonicalRequirement =
            "Authoring handles are phase-bound and definitions are frozen";
        const string callbackLocalScopeClause =
            "A nested, branch, item, leased, or callback-local scope handle SHALL expire";
        string[] lifecycleStates = ["Open", "JoinPending", "Frozen"];
        string[] lifecycleCodes =
        [
            "SFE-AUTH-LIFECYCLE-001",
            "SFE-AUTH-LIFECYCLE-002",
            "SFE-AUTH-LIFECYCLE-003",
            "SFE-AUTH-LIFECYCLE-004",
            "SFE-AUTH-LIFECYCLE-005"
        ];
        string[] evidenceMembers =
        [
            "EphemeralParallelJoin_SupersedesRootAndReturnsSuccessorEpochFacade",
            "DurableJoinSelection_IsSingleUseAndRejectedSelectionDoesNotMutateGraph",
            "EphemeralRootTerminal_FreezesSnapshotAndRepeatedBuildsAreStable",
            "CallbackHandle_ExpiresWhenCallbackReturns",
            "DurableConcurrentAuthoring_AdmitsOneAtomicWinnerAndRejectsLoserWithoutGraphMutation"
        ];

        var root = FixtureDefinitions.RepositoryRoot();
        var numberedPath = Path.Combine(root, "docs", "specs", "04-requirements-core-runtime.md");
        var numbered = NormalizeLineEndings(File.ReadAllText(numberedPath));
        var heading = Regex.Match(
            numbered,
            $@"(?m)^### {Regex.Escape(requirementId)} Authoring sessions have one explicit lifecycle$");
        heading.Success.Should().BeTrue("Task 6.1 must add one stable numbered lifecycle requirement");
        Regex.Matches(numbered, $@"(?m)^### {Regex.Escape(requirementId)}(?:\s|$)")
            .Should().ContainSingle("the stable requirement ID must have exactly one owner");
        var nextHeading = numbered.IndexOf("\n##", heading.Index + heading.Length, StringComparison.Ordinal);
        var sectionEnd = nextHeading < 0 ? numbered.Length : nextHeading;
        var numberedBlock = numbered[heading.Index..sectionEnd];

        lifecycleStates.Should().OnlyContain(state => numberedBlock.Contains($"`{state}`", StringComparison.Ordinal));
        lifecycleCodes.Should().OnlyContain(code => numberedBlock.Contains($"`{code}`", StringComparison.Ordinal));
        numberedBlock.Should().Contain("Its state SHALL be exactly `Open`, `JoinPending`, or `Frozen`");
        numberedBlock.Should().Contain("session, authoring epoch, and lexical-scope token");
        numberedBlock.Should().Contain("atomically move the session from `Open` to `JoinPending`");
        numberedBlock.Should().Contain("capture one immutable authored-graph snapshot");
        numberedBlock.Should().Contain("before mutating the graph");

        var canonicalPath = Path.Combine(root, "openspec", "specs", "workflow-authoring", "spec.md");
        var canonical = ReadRequirementBlocks(root, canonicalPath, isDelta: false)
            .Single(requirement => requirement.Requirement == canonicalRequirement);
        var reshapePath = Path.Combine(
            root,
            "openspec",
            "changes",
            "reshape-developer-facing-interfaces",
            "specs",
            "workflow-authoring",
            "spec.md");
        var reshape = ReadRequirementBlocks(root, reshapePath, isDelta: true)
            .Single(requirement => requirement.Requirement == canonicalRequirement);
        canonical.Block.Should().Be(
            reshape.Block,
            "the canonical lifecycle requirement must remain byte-equivalent to its active owning delta");
        foreach (var block in new[] { canonical.Block, reshape.Block })
        {
            Regex.Replace(block, @"\s+", " ")
                .Should().Contain(
                    callbackLocalScopeClause,
                    "both normative owners must keep callback-local scope handles inside the lifecycle contract");
        }

        lifecycleStates.Should().OnlyContain(state => canonical.Block.Contains($"`{state}`", StringComparison.Ordinal));
        canonical.Block.Should().Contain("Every builder handle SHALL be valid only for the session epoch and lexical scope");
        canonical.Block.Should().Contain("SHALL leave the authored graph unchanged");

        var evidencePath = Path.Combine(
            root,
            "tests",
            "OrcaCore.Core.Tests",
            "Building",
            "AuthoringLifecycleTests.cs");
        var evidence = NormalizeLineEndings(File.ReadAllText(evidencePath));
        evidence.Should().Contain($"[Trait(\"Requirement\", \"{requirementId}\")]");
        evidence.Should().NotContain(
            "[Trait(\"AC\", \"AC-021\")]",
            "the lifecycle suite must not reclaim the unrelated lambda-mode acceptance criterion");
        foreach (var member in evidenceMembers)
        {
            var declaration = Regex.Match(
                evidence,
                $@"(?ms)(?<attributes>(?:^[ \t]*\[[^\n]+\][ \t]*\n)+)[ \t]*public[ \t]+(?:async[ \t]+)?(?:void|Task)[ \t]+{Regex.Escape(member)}[ \t]*\(",
                RegexOptions.CultureInvariant);
            declaration.Success.Should().BeTrue("{0} must remain a discovered lifecycle test", member);
            var attributes = declaration.Groups["attributes"].Value;
            attributes.Should().MatchRegex(@"(?m)^[ \t]*\[(?:Fact|Theory)(?:\]|\()", "{0} must be executable by xUnit", member);
            attributes.Should().NotContain("Skip", "{0} must not be disabled", member);
        }

        var lambdaEvidence = NormalizeLineEndings(File.ReadAllText(Path.Combine(
            root,
            "tests",
            "OrcaCore.Core.Tests",
            "Building",
            "StagedWorkflowBuilderTests.cs")));
        lambdaEvidence.Should().Contain(
            "[Trait(\"AC\", \"AC-021\")]",
            "removing AC-021 from the lifecycle suite must not orphan its actual lambda-mode evidence");

        var ci = NormalizeLineEndings(File.ReadAllText(Path.Combine(
            root,
            ".github",
            "workflows",
            "ci.yml")));
        var lifecycleSteps = ReadCiWorkflowSteps(ci)
            .Where(step => Regex.IsMatch(
                step.Value,
                @"(?m)^[ \t]*-[ \t]+name:[ \t]+Authoring lifecycle requirement evidence[ \t]*$",
                RegexOptions.CultureInvariant))
            .ToArray();
        lifecycleSteps.Should().ContainSingle(
            "CI must contain one dedicated authoring-lifecycle requirement evidence step");
        var lifecycleCommand = NormalizeCiWorkflowStep(lifecycleSteps[0]).Trim();
        lifecycleCommand.Should().Be(
            "- name: Authoring lifecycle requirement evidence run: > dotnet test " +
            "tests/OrcaCore.Core.Tests/OrcaCore.Core.Tests.csproj --no-build --no-restore " +
            "-c Release --filter \"Requirement=CR-009a\" --logger trx --results-directory TestResults");
    }

    [Fact]
    public void Task62_CoreRuntimeDocumentsWorkflowFailureProvenanceAndExecutableEvidence()
    {
        const string requirementId = "CR-014a";
        const string authoritativeRequirement =
            "Authoring lifecycle, fingerprint coverage, and failure provenance are executable";
        string[] numberedClauses =
        [
            "exactly one immutable `AuthoredLocation`",
            "exactly one runtime-created `FailureOccurrence`",
            "closed to `Root`, `Branch(AuthoredBranchId)`, and `Item(index)`",
            "attach when the failure is created",
            "Propagating one failure SHALL preserve",
            "fixed branches ordered by authored branch order",
            "dynamic items ordered by item index",
            "versioned closed discriminator allowlist `root`/`branch`/`item`",
            "Unknown discriminator kinds or versions"
        ];

        var root = FixtureDefinitions.RepositoryRoot();
        var numberedPath = Path.Combine(root, "docs", "specs", "04-requirements-core-runtime.md");
        var numbered = NormalizeLineEndings(File.ReadAllText(numberedPath));
        var heading = Regex.Match(
            numbered,
            $@"(?m)^### {Regex.Escape(requirementId)} Workflow failures retain authored and runtime occurrence provenance$");
        heading.Success.Should().BeTrue("Task 6.2 must add one stable numbered failure-provenance requirement");
        Regex.Matches(numbered, $@"(?m)^### {Regex.Escape(requirementId)}(?:\s|$)")
            .Should().ContainSingle("the stable requirement ID must have exactly one owner");
        var nextHeading = numbered.IndexOf("\n##", heading.Index + heading.Length, StringComparison.Ordinal);
        var sectionEnd = nextHeading < 0 ? numbered.Length : nextHeading;
        var numberedBlock = numbered[heading.Index..sectionEnd];
        Sha256(Encoding.UTF8.GetBytes(numberedBlock)).Should().Be(
            "3ad768ef333579bb79654ec632936b83e686aaf7972e07d10aa7621873bef9d0",
            "the complete CR-014a block is immutable reviewed text, so appended contradictions or " +
            "unreviewed clause movement must fail rather than coexist with required fragments");
        numberedClauses.Should().OnlyContain(clause =>
            numberedBlock.Contains(clause, StringComparison.Ordinal));

        var taskLedger = NormalizeLineEndings(File.ReadAllText(Path.Combine(
            root,
            "openspec",
            "changes",
            "harmonize-downstream-capability-specs",
            "tasks.md")));
        const string task63Heading =
            "- [x] 6.3 Add acceptance criteria in `docs/specs/12-acceptance-criteria.md`";
        var task63Start = taskLedger.IndexOf(task63Heading, StringComparison.Ordinal);
        task63Start.Should().BeGreaterThanOrEqualTo(0);
        var task64Boundary = Regex.Match(
            taskLedger[task63Start..],
            @"(?m)^- \[[ xX]\] 6\.4 ",
            RegexOptions.CultureInvariant);
        task64Boundary.Success.Should().BeTrue(
            "Task 6.3 evidence must terminate at Task 6.4 regardless of the successor task's state");
        var task63End = task63Start + task64Boundary.Index;
        var task63Block = Regex.Replace(taskLedger[task63Start..task63End], @"\s+", " ");
        string[] task63Clauses =
        [
            "`quality-and-verification` executable-evidence requirement",
            "`structured-fiber-execution` ordering contract",
            "public-contract companion",
            "one owning join failure",
            "authored-branch and dynamic-item ordering keys",
            "non-negative item indexes",
            "creation-time attachment",
            "unchanged one-failure propagation",
            "ordered per-cause provenance",
            "rejection of unknown, missing, or malformed fixed-codec occurrence data",
            "must not reuse `AC-022`"
        ];
        task63Clauses.Should().OnlyContain(clause =>
            task63Block.Contains(clause, StringComparison.Ordinal));

        var canonicalPath = Path.Combine(root, "openspec", "specs", "quality-and-verification", "spec.md");
        var canonical = ReadRequirementBlocks(root, canonicalPath, isDelta: false)
            .Single(requirement => requirement.Requirement == authoritativeRequirement);
        var reshapePath = Path.Combine(
            root,
            "openspec",
            "changes",
            "reshape-developer-facing-interfaces",
            "specs",
            "quality-and-verification",
            "spec.md");
        var reshape = ReadRequirementBlocks(root, reshapePath, isDelta: true)
            .Single(requirement => requirement.Requirement == authoritativeRequirement);
        canonical.Block.Should().Be(
            reshape.Block,
            "the approved executable failure-provenance requirement must remain synchronized");
        var authoritativeBlock = Regex.Replace(canonical.Block, @"\s+", " ");
        string[] authoritativeClauses =
        [
            "failure provenance attaches at failure creation",
            "root/branch/item occurrence constructors are runtime-only",
            "one-failure propagation is unchanged",
            "multiple causes retain ordered individual provenance",
            "closed `root`/`branch`/`item` discriminator allowlist round-trips through `orcacore-json-v1`"
        ];
        authoritativeClauses.Should().OnlyContain(clause =>
            authoritativeBlock.Contains(clause, StringComparison.Ordinal));

        var coreEvidencePath = Path.Combine(
            root,
            "tests",
            "OrcaCore.Core.Tests",
            "Execution",
            "FailureProvenanceTests.cs");
        var coreEvidence = NormalizeLineEndings(File.ReadAllText(coreEvidencePath));
        coreEvidence.Should().Contain($"[Trait(\"Requirement\", \"{requirementId}\")]");
        coreEvidence.Should().NotContain(
            "[Trait(\"AC\", \"AC-022\")]",
            "failure provenance must not claim the structural-fingerprint acceptance criterion");
        var fingerprintEvidence = NormalizeLineEndings(File.ReadAllText(Path.Combine(
            root,
            "tests",
            "OrcaCore.Core.Tests",
            "Compilation",
            "PublicDefinitionCompilerContractTests.cs")));
        string[] fingerprintMembers =
        [
            "Fingerprint_IsDeterministicAndChangesWithStructureAndOutcome",
            "Fingerprint_IgnoresCapturedOpaqueSelectorConfiguration"
        ];
        foreach (var member in fingerprintMembers)
        {
            var declaration = Regex.Match(
                fingerprintEvidence,
                $@"(?ms)(?<attributes>(?:^[ \t]*\[[^\n]+\][ \t]*\n)+)[ \t]*public[ \t]+void[ \t]+{Regex.Escape(member)}[ \t]*\(",
                RegexOptions.CultureInvariant);
            declaration.Success.Should().BeTrue("{0} must remain discovered AC-022 evidence", member);
            declaration.Groups["attributes"].Value.Should().Contain("[Trait(\"AC\", \"AC-022\")]");
        }

        string[] coreMembers =
        [
            "FailureOccurrence_IsTheExactClosedRuntimeCreatedUnion",
            "DetachedFailureGraph_PreservesProvenanceByValueWithoutSharingReferences",
            "AggregateFailures_PreservesSingleIdentityAndUsesOwningProvenanceForMany",
            "FixedCodec_RoundTripsTheVersionedClosedOccurrenceAllowlist",
            "FixedCodec_RejectsUnknownOrMalformedOccurrence"
        ];
        foreach (var member in coreMembers)
        {
            var declaration = Regex.Match(
                coreEvidence,
                $@"(?ms)(?<attributes>(?:^[ \t]*\[[^\n]+\][ \t]*\n)+)[ \t]*public[ \t]+void[ \t]+{Regex.Escape(member)}[ \t]*\(",
                RegexOptions.CultureInvariant);
            declaration.Success.Should().BeTrue("{0} must remain discovered requirement evidence", member);
            var attributes = declaration.Groups["attributes"].Value;
            attributes.Should().MatchRegex(@"(?m)^[ \t]*\[(?:Fact|Theory)(?:\]|\()", "{0} must be executable by xUnit", member);
            attributes.Should().NotContain("Skip", "{0} must not be disabled", member);
        }

        (string Path, string Member, string[] Fragments)[] runtimeEvidence =
        [
            (
                "tests/OrcaCore.Engine.Ephemeral.Tests/Execution/StructuredFiberExecutionPublicTests.cs",
                "SelectedParallel_WhenAllOutcomesMergesOrderedSuccessAndFailureData",
                [
                    "workflow:$/n:00000001/parallel:00000000/n:00000000",
                    "FailureOccurrence.Branch"
                ]),
            (
                "tests/OrcaCore.Engine.Durable.Tests/Driver/DurableFailureProvenanceTests.cs",
                "SelectedParallel_WhenAllOutcomesPreservesOrderedFailureProvenance",
                [
                    "failing:failure:WF-LEGACY-LIFECYCLE",
                    "workflow:$/n:00000001/parallel:00000000/n:00000000",
                    "FailureOccurrence.Branch"
                ])
        ];
        foreach (var evidence in runtimeEvidence)
        {
            var source = NormalizeLineEndings(File.ReadAllText(Path.Combine(
                root,
                evidence.Path.Replace('/', Path.DirectorySeparatorChar))));
            var projectPath = evidence.Path.Contains("Engine.Ephemeral.Tests", StringComparison.Ordinal)
                ? "tests/OrcaCore.Engine.Ephemeral.Tests/OrcaCore.Engine.Ephemeral.Tests.csproj"
                : "tests/OrcaCore.Engine.Durable.Tests/OrcaCore.Engine.Durable.Tests.csproj";
            var project = NormalizeLineEndings(File.ReadAllText(Path.Combine(
                root,
                projectPath.Replace('/', Path.DirectorySeparatorChar))));
            var projectDirectory = projectPath[..projectPath.LastIndexOf('/')];
            var compilePath = evidence.Path[(projectDirectory.Length + 1)..].Replace('/', '\\');
            project.Should().NotContain(
                $"<Compile Remove=\"{compilePath}\"",
                "{0} must be compile-included rather than source-only evidence",
                evidence.Path);
            var declaration = Regex.Match(
                source,
                $@"(?ms)(?<attributes>(?:^[ \t]*\[[^\n]+\][ \t]*\n)+)[ \t]*public[ \t]+(?:async[ \t]+Task|void)[ \t]+{Regex.Escape(evidence.Member)}[ \t]*\(",
                RegexOptions.CultureInvariant);
            declaration.Success.Should().BeTrue("{0} must remain discovered runtime evidence", evidence.Member);
            var attributes = declaration.Groups["attributes"].Value;
            attributes.Should().Contain($"[Trait(\"Requirement\", \"{requirementId}\")]");
            attributes.Should().MatchRegex(@"(?m)^[ \t]*\[Fact\]", "{0} must be executable by xUnit", evidence.Member);
            attributes.Should().NotContain("Skip", "{0} must not be disabled", evidence.Member);
            evidence.Fragments.Should().OnlyContain(fragment =>
                source.Contains(fragment, StringComparison.Ordinal));
        }

        var ci = NormalizeLineEndings(File.ReadAllText(Path.Combine(
            root,
            ".github",
            "workflows",
            "ci.yml")));
        var provenanceSteps = ReadCiWorkflowSteps(ci)
            .Where(step => Regex.IsMatch(
                step.Value,
                @"(?m)^[ \t]*-[ \t]+name:[ \t]+Failure provenance requirement evidence[ \t]*$",
                RegexOptions.CultureInvariant))
            .ToArray();
        provenanceSteps.Should().ContainSingle(
            "CI must contain one dedicated failure-provenance requirement evidence step");
        var provenanceCommand = NormalizeCiWorkflowStep(provenanceSteps[0]).Trim();
        provenanceCommand.Should().Be(
            "- name: Failure provenance requirement evidence run: > dotnet test " +
            "tests/OrcaCore.Core.Tests/OrcaCore.Core.Tests.csproj --no-build --no-restore " +
            "-c Release --filter \"Requirement=CR-014a\" --logger trx --results-directory TestResults && " +
            "dotnet test tests/OrcaCore.Engine.Ephemeral.Tests/OrcaCore.Engine.Ephemeral.Tests.csproj " +
            "--no-build --no-restore -c Release --filter \"Requirement=CR-014a\" --logger trx " +
            "--results-directory TestResults && dotnet test " +
            "tests/OrcaCore.Engine.Durable.Tests/OrcaCore.Engine.Durable.Tests.csproj --no-build " +
            "--no-restore -c Release --filter \"Requirement=CR-014a\" --logger trx " +
            "--results-directory TestResults");
    }

    [Fact]
    public void Task63_AcceptanceCriteriaMapLifecycleAndFailureProvenanceBidirectionally()
    {
        var root = FixtureDefinitions.RepositoryRoot();
        var requirements = NormalizeLineEndings(File.ReadAllText(Path.Combine(
            root, "docs", "specs", "04-requirements-core-runtime.md")));
        var acceptance = NormalizeLineEndings(File.ReadAllText(Path.Combine(
            root, "docs", "specs", "12-acceptance-criteria.md")));

        var lifecycleRequirement = ReadNumberedRequirementBlock(
            requirements, "CR-009a Authoring sessions have one explicit lifecycle");
        var failureRequirement = ReadNumberedRequirementBlock(
            requirements, "CR-014a Workflow failures retain authored and runtime occurrence provenance");
        Sha256(Encoding.UTF8.GetBytes(lifecycleRequirement)).Should().Be(
            "085fb9753a97838f8798f5443c1b6e444eda392ef8a06f3c9531cd56726856f8",
            "the complete CR-009a block is immutable reviewed text, so appended contradictions or " +
            "unreviewed clause movement must fail rather than coexist with the acceptance backlink");
        lifecycleRequirement.Should().Contain("Acceptance criterion: `AC-028`.");
        failureRequirement.Should().Contain("Acceptance criterion: `AC-029`.");
        lifecycleRequirement.Should().NotContain("AC-029");
        failureRequirement.Should().NotContain("AC-028");
        failureRequirement.Should().NotContain("AC-022");

        var lifecycleCriterion = ReadAcceptanceCriterionBlock(acceptance, "AC-028");
        var failureCriterion = ReadAcceptanceCriterionBlock(acceptance, "AC-029");
        Regex.Replace(lifecycleCriterion, @"\s+", " ").Should().ContainAll(
            "`Open` to `JoinPending`",
            "successor `Open` epoch",
            "root terminal freezes one immutable snapshot",
            "before graph mutation",
            "[CR-009a]");
        Regex.Replace(failureCriterion, @"\s+", " ").Should().ContainAll(
            "runtime-created occurrence at creation",
            "One-failure propagation preserves the failure unchanged",
            "one owning failure",
            "authored branch order",
            "dynamic item index order",
            "non-negative item indexes",
            "rejects unknown versions or discriminators",
            "missing variant data",
            "malformed payloads rather than coercing them",
            "[CR-014a]",
            "`quality-and-verification` executable evidence",
            "`structured-fiber-execution` join ordering",
            "public-contract companion");
        RequireMarkdownLinkTarget(
            root,
            "docs/specs/12-acceptance-criteria.md",
            failureCriterion,
            "`quality-and-verification` executable evidence",
            "../../openspec/specs/quality-and-verification/spec.md",
            "requirement-authoring-lifecycle-fingerprint-coverage-and-failure-provenance-are-executable",
            "### Requirement: Authoring lifecycle, fingerprint coverage, and failure provenance are executable");
        RequireMarkdownLinkTarget(
            root,
            "docs/specs/12-acceptance-criteria.md",
            failureCriterion,
            "`structured-fiber-execution` join ordering",
            "../../openspec/specs/structured-fiber-execution/spec.md",
            "requirement-join-policies-define-one-scope-outcome",
            "### Requirement: Join policies define one scope outcome");
        RequireMarkdownLinkTarget(
            root,
            "docs/specs/12-acceptance-criteria.md",
            failureCriterion,
            "public-contract companion",
            "17-selected-mode-capability-matrix.md",
            expectedAnchor: null,
            expectedHeading: null);
        lifecycleCriterion.Should().NotContain("CR-014a");
        failureCriterion.Should().NotContain("CR-009a");
        failureCriterion.Should().NotContain("AC-022");

        var lifecycleEvidence = NormalizeLineEndings(File.ReadAllText(Path.Combine(
            root, "tests", "OrcaCore.Core.Tests", "Building", "AuthoringLifecycleTests.cs")));
        var lifecycleClass = Regex.Match(
            lifecycleEvidence,
            @"(?ms)(?<attributes>(?:^[ \t]*\[[^\n]+\][ \t]*\n)+)[ \t]*public[ \t]+sealed[ \t]+class[ \t]+AuthoringLifecycleTests(?:\s|$)",
            RegexOptions.CultureInvariant);
        lifecycleClass.Success.Should().BeTrue("AuthoringLifecycleTests must remain discovered AC-028 evidence");
        lifecycleClass.Groups["attributes"].Value.Should().ContainAll(
            "[Trait(\"Requirement\", \"CR-009a\")]",
            "[Trait(\"AC\", \"AC-028\")]");
        var coreFailureEvidence = NormalizeLineEndings(File.ReadAllText(Path.Combine(
            root, "tests", "OrcaCore.Core.Tests", "Execution", "FailureProvenanceTests.cs")));
        var failureClass = Regex.Match(
            coreFailureEvidence,
            @"(?ms)(?<attributes>(?:^[ \t]*\[[^\n]+\][ \t]*\n)+)[ \t]*public[ \t]+sealed[ \t]+class[ \t]+FailureProvenanceTests(?:\s|$)",
            RegexOptions.CultureInvariant);
        failureClass.Success.Should().BeTrue("FailureProvenanceTests must remain discovered AC-029 evidence");
        failureClass.Groups["attributes"].Value.Should().ContainAll(
            "[Trait(\"Requirement\", \"CR-014a\")]",
            "[Trait(\"AC\", \"AC-029\")]");
        coreFailureEvidence.Should().NotContain("[Trait(\"AC\", \"AC-022\")]");

        (string Path, string Member)[] runtimeEvidence =
        [
            ("tests/OrcaCore.Engine.Ephemeral.Tests/Execution/StructuredFiberExecutionPublicTests.cs",
                "SelectedParallel_WhenAllOutcomesMergesOrderedSuccessAndFailureData"),
            ("tests/OrcaCore.Engine.Durable.Tests/Driver/DurableFailureProvenanceTests.cs",
                "SelectedParallel_WhenAllOutcomesPreservesOrderedFailureProvenance")
        ];
        foreach (var evidence in runtimeEvidence)
        {
            var source = NormalizeLineEndings(File.ReadAllText(Path.Combine(
                root, evidence.Path.Replace('/', Path.DirectorySeparatorChar))));
            var declaration = Regex.Match(
                source,
                $@"(?ms)(?<attributes>(?:^[ \t]*\[[^\n]+\][ \t]*\n)+)[ \t]*public[ \t]+async[ \t]+Task[ \t]+{Regex.Escape(evidence.Member)}[ \t]*\(",
                RegexOptions.CultureInvariant);
            declaration.Success.Should().BeTrue("{0} must remain executable AC-029 evidence", evidence.Member);
            declaration.Groups["attributes"].Value.Should().ContainAll(
                "[Trait(\"Requirement\", \"CR-014a\")]",
                "[Trait(\"AC\", \"AC-029\")]");
        }

        var repositoryGuard = NormalizeLineEndings(File.ReadAllText(Path.Combine(
            root, "tests", "OrcaCore.Core.Tests", "RepositoryGuardTests.cs")));
        repositoryGuard.Should().Contain(
            "AcceptanceCriterionCatalog_HasTraitCoverageOrExplicitWaiver");
        repositoryGuard.Should().Contain(
            "AcceptanceCriterionWaivers_AreCatalogedReasonedAndNotAlreadyCovered");

        var ci = NormalizeLineEndings(File.ReadAllText(Path.Combine(root, ".github", "workflows", "ci.yml")));
        var acceptanceSteps = ReadCiWorkflowSteps(ci)
            .Where(step => Regex.IsMatch(
                step.Value,
                @"(?m)^[ \t]*-[ \t]+name:[ \t]+Acceptance harmonization evidence[ \t]*$",
                RegexOptions.CultureInvariant))
            .ToArray();
        acceptanceSteps.Should().ContainSingle();
        NormalizeCiWorkflowStep(acceptanceSteps[0]).Trim().Should().Be(
            "- name: Acceptance harmonization evidence run: > dotnet test " +
            "tests/OrcaCore.Core.Tests/OrcaCore.Core.Tests.csproj --no-build --no-restore " +
            "-c Release --filter \"AC=AC-028|AC=AC-029\" --logger trx --results-directory " +
            "TestResults && dotnet test tests/OrcaCore.Engine.Ephemeral.Tests/" +
            "OrcaCore.Engine.Ephemeral.Tests.csproj --no-build --no-restore -c Release " +
            "--filter \"AC=AC-029\" --logger trx --results-directory TestResults && dotnet test " +
            "tests/OrcaCore.Engine.Durable.Tests/OrcaCore.Engine.Durable.Tests.csproj --no-build " +
            "--no-restore -c Release --filter \"AC=AC-029\" --logger trx --results-directory TestResults");
    }

    [Fact]
    public void Task64_MaxActiveFibersMentionsAreHistoricalOrExplicitlyNegative()
    {
        var root = FixtureDefinitions.RepositoryRoot();
        var productMentions = Directory
            .EnumerateFiles(Path.Combine(root, "src"), "*.cs", SearchOption.AllDirectories)
            .Where(path => !IsGeneratedBuildPath(path))
            .Where(path => File.ReadAllText(path).Contains(RetiredMaxActiveFibersName, StringComparison.Ordinal))
            .Select(path => Path.GetRelativePath(root, path).Replace('\\', '/'))
            .Order(StringComparer.Ordinal)
            .ToArray();
        productMentions.Should().BeEmpty(
            "the retired live-fiber quantity must not return as a current product-source claim");

        var activeDocuments = new[] { Path.Combine(root, "docs"), Path.Combine(root, "openspec") }
            .SelectMany(directory => Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories))
            .Where(path => ActiveDocumentationExtensions.Contains(
                Path.GetExtension(path),
                StringComparer.OrdinalIgnoreCase))
            .Select(path => new
            {
                Path = Path.GetRelativePath(root, path).Replace('\\', '/'),
                Content = NormalizeLineEndings(OpenSpec24History.ReadAllText(path))
            })
            .Where(document => !IsImmutableDocumentationPath(document.Path))
            .Where(document => document.Content.Contains(RetiredMaxActiveFibersName, StringComparison.Ordinal))
            .Select(document =>
                $"{document.Path}\t{Regex.Matches(document.Content, Regex.Escape(RetiredMaxActiveFibersName), RegexOptions.CultureInvariant).Count}")
            .Order(StringComparer.Ordinal)
            .ToArray();
        activeDocuments.Should().Equal(
        [
            "docs/specs/18-semantic-appendix.md\t1",
            "openspec/changes/harmonize-downstream-capability-specs/artifacts/task-6-4-max-active-fibers-disposition-2026-09-01.md\t4",
            "openspec/changes/harmonize-downstream-capability-specs/artifacts/task-6-4-rejection-remediation-2026-09-02.md\t1",
            "openspec/changes/harmonize-downstream-capability-specs/tasks.md\t1",
            "openspec/changes/reshape-developer-facing-interfaces/AMENDMENT-2026-07-28-root-only-fanout-and-authoring-lifecycle.md\t13",
            "openspec/changes/reshape-developer-facing-interfaces/design.md\t1",
            "openspec/changes/reshape-developer-facing-interfaces/proposal.md\t1",
            "openspec/changes/reshape-developer-facing-interfaces/tasks.md\t1"
        ],
            "every non-review mention must remain in its reviewed negative or dated-history owner");

        var semanticAppendix = NormalizeLineEndings(OpenSpec24History.ReadAllText(Path.Combine(
            root, "docs", "specs", "18-semantic-appendix.md")));
        var excludedClaimsStart = semanticAppendix.IndexOf(
            DeliberatelyExcludedClaimsHeading, StringComparison.Ordinal);
        excludedClaimsStart.Should().BeGreaterThanOrEqualTo(0);
        semanticAppendix[excludedClaimsStart..].Should().Contain(
            "`MaxActiveFibers` or another third live-fiber admission quantity exists in the current implementation.\n" +
            "  Task 5.13 removed that quantity",
            "the former current-source claim must be retained only as an explicitly excluded claim");

        var excludedClaimsEnd = semanticAppendix.IndexOf(
            "\n## ",
            excludedClaimsStart + DeliberatelyExcludedClaimsHeading.Length,
            StringComparison.Ordinal);
        var excludedClaimsBlock = semanticAppendix[
            excludedClaimsStart..(excludedClaimsEnd < 0 ? semanticAppendix.Length : excludedClaimsEnd)];
        Sha256(Encoding.UTF8.GetBytes(excludedClaimsBlock)).Should().Be(
            DeliberatelyExcludedClaimsSha256,
            "the complete deliberately-excluded claim set must remain immutable, including the independent fan-out-rank exclusion");

        var semanticAppendixSourcePath = Path.Combine(
            root, "openspec", "changes", "reshape-developer-facing-interfaces", "artifacts",
            "semantic-appendix.md");
        var semanticAppendixSourceBytes = File.ReadAllBytes(semanticAppendixSourcePath);
        Sha256(semanticAppendixSourceBytes).Should().Be(
            SemanticAppendixSourceSha256,
            "the immutable semantic-appendix source must not drift coherently with its published projection");
        var semanticAppendixSource = NormalizeLineEndings(
            Encoding.UTF8.GetString(semanticAppendixSourceBytes));
        BuildPublishedSemanticAppendix(semanticAppendixSource).Should().Be(
            semanticAppendix,
            "the complete canonical appendix must remain the exact published projection of its immutable source artifact");

        var reshapeProposal = NormalizeLineEndings(File.ReadAllText(Path.Combine(
            root, "openspec", "changes", "reshape-developer-facing-interfaces", "proposal.md")));
        reshapeProposal.Should().Contain("Remove implementation-only `MaxActiveFibers`");
        var reshapeDesign = NormalizeLineEndings(File.ReadAllText(Path.Combine(
            root, "openspec", "changes", "reshape-developer-facing-interfaces", "design.md")));
        reshapeDesign.Should().Contain("`MaxActiveFibers` quantity has no normative owner and is removed");
        var reshapeTasks = NormalizeLineEndings(File.ReadAllText(Path.Combine(
            root, "openspec", "changes", "reshape-developer-facing-interfaces", "tasks.md")));
        reshapeTasks.Should().Contain("- [x] 5.13 Remove `MaxActiveFibers`");

        var datedAmendment = NormalizeLineEndings(File.ReadAllText(Path.Combine(
            root, "openspec", "changes", "reshape-developer-facing-interfaces",
            "AMENDMENT-2026-07-28-root-only-fanout-and-authoring-lifecycle.md")));
        datedAmendment.Should().StartWith("# Amendment 2026-07-28");
        datedAmendment.Should().Contain("## Revision history");

        var harmonizationTasks = NormalizeLineEndings(File.ReadAllText(Path.Combine(
            root, HarmonizationTaskLedgerPath.Replace('/', Path.DirectorySeparatorChar))));
        var task = Regex.Match(
            harmonizationTasks,
            @"(?ms)^- \[x\] 6\.4 .*?(?=^- \[[ xX]\] 6\.5 )",
            RegexOptions.CultureInvariant);
        task.Success.Should().BeTrue("Task 6.4 must remain completed with its explicit disposition");
        task.Value.Should().Contain(RetiredMaxActiveFibersName);
        task.Value.Should().Contain("**Completed:**");
    }

    [Fact]
    public void Task65_PublicAuthoringCompanionRemainsUnchangedAndLifecycleInternalsStayNonPublic()
    {
        var root = FixtureDefinitions.RepositoryRoot();
        var contract = FixtureDefinitions.Read<V1PublicContract>(
            "tests/OrcaCore.DeveloperSurface.Guards/Fixtures/v1-public-contract.json");
        var companionBytes = File.ReadAllBytes(Path.Combine(
            root, "docs", "specs", "17-public-authoring-contract.cs"));
        contract.CompanionSha256.ToLowerInvariant().Should().Be(
            PublicAuthoringCompanionSha256,
            "the mutable contract fixture must reproduce the source-owned reviewed companion pin");
        Sha256(companionBytes).Should().Be(
            PublicAuthoringCompanionSha256,
            "the source-pinned current normative declaration companion includes only the reviewed transition");

        var companion = NormalizeLineEndings(Encoding.UTF8.GetString(companionBytes));
        companion.Should().NotContainAny(
            AuthoringLifecycleImplementationTypeNames,
            "authoring-session state, handles, and tokens are implementation details rather than public declarations");

        var lifecycleSources = NormalizeLineEndings(File.ReadAllText(Path.Combine(
                root, "src", "OrcaCore.Core", "Building", "AuthoringLifecycle.cs"))) +
            NormalizeLineEndings(File.ReadAllText(Path.Combine(
                root, "src", "OrcaCore.Core", "Building", "SelectedWorkflowBuilder.cs")));
        lifecycleSources.Should().Contain("internal enum AuthoringSessionState");
        lifecycleSources.Should().Contain("internal sealed class AuthoringLifecycleSession");
        lifecycleSources.Should().Contain("internal abstract class WorkflowAuthoringSession");

        var approved = PublicApiBaseline.ReadApproved();
        approved["OrcaCore.Core"].Should().Be(
            EmptyCorePublicApiBaseline,
            "the assembly that owns authoring-session internals intentionally exports no public API");
        var actual = PublicApiBaseline.CaptureCurrent();
        PublicApiBaseline.Diff(approved, actual).Should().BeEmpty(
            "the exhaustive twelve-assembly baseline must independently reject any leaked lifecycle type");
        var completePublicSurface = string.Join('\n', actual.Values);
        completePublicSurface.Should().NotContainAny(AuthoringLifecycleImplementationTypeNames);

        var taskLedger = NormalizeLineEndings(File.ReadAllText(Path.Combine(
            root, HarmonizationTaskLedgerPath.Replace('/', Path.DirectorySeparatorChar))));
        var task = Regex.Match(
            taskLedger,
            @"(?ms)^- \[x\] 6\.5 .*?(?=^- \[[ xX]\] 6\.6 )",
            RegexOptions.CultureInvariant);
        task.Success.Should().BeTrue("Task 6.5 must retain its explicit reviewed decision");
        task.Value.Should().Contain("**Completed:**");
        task.Value.Should().Contain("deliberately byte-unchanged");
        task.Value.Should().Contain("exhaustive twelve-assembly public API baseline");
        task.Value.Should().Contain(Task65PostReviewHardeningDecision);
        task.Value.Should().Contain(Task65SecondReviewHardeningDecision);

        var design = NormalizeLineEndings(File.ReadAllText(Path.Combine(
            root, HarmonizationDesignPath.Replace('/', Path.DirectorySeparatorChar))));
        design.Should().Contain(
            Task65CompleteDesignDecision,
            "Task 6.5's complete design decision must survive active-freeze archival");
    }

    [Fact]
    public void Task66_FutureCapabilityRegistryUsesOneCrossTreeNameAndSeparatesRemovedConcepts()
    {
        var root = FixtureDefinitions.RepositoryRoot();
        var registry = NormalizeLineEndings(File.ReadAllText(Path.Combine(
            root, FutureCapabilityRegistryDocumentPath.Replace('/', Path.DirectorySeparatorChar))));
        var registrySection = ReadExactMarkdownSection(registry, FutureCapabilityRegistryHeading);
        var deferredMarker = $"\n{DeferredCapabilitiesHeading}\n";
        var removedMarker = $"\n{RemovedConceptsHeading}\n";
        var deferredStart = registrySection.IndexOf(deferredMarker, StringComparison.Ordinal);
        var removedStart = registrySection.IndexOf(removedMarker, StringComparison.Ordinal);
        deferredStart.Should().BeGreaterThanOrEqualTo(
            0,
            "the future-capability registry must expose a named deferred-capability subsection");
        removedStart.Should().BeGreaterThan(
            deferredStart,
            "removed concepts must remain searchable without being classified as deferred work");

        var nextSubsectionStart = registrySection.IndexOf(
            "\n### ",
            removedStart + removedMarker.Length,
            StringComparison.Ordinal);
        var removedEnd = nextSubsectionStart < 0 ? registrySection.Length : nextSubsectionStart;
        var deferredSection = registrySection[deferredStart..removedStart];
        var removedSection = registrySection[removedStart..removedEnd];
        var nonRemovedSection = registrySection[..removedStart] + registrySection[removedEnd..];
        deferredSection.Should().Contain(FutureCapabilityRegistryTableHeading);
        foreach (var removedConcept in RemovedConceptRegistryNames)
        {
            ContainsIdentifierToken(nonRemovedSection, removedConcept).Should().BeFalse(
                $"removed concept {removedConcept} must not be a future promise outside the exact removed subsection");
            ContainsIdentifierToken(removedSection, removedConcept).Should().BeTrue(
                $"removed concept {removedConcept} must remain explicitly searchable");
        }

        foreach (var binding in FutureCapabilityRegistryRequirementBindings)
        {
            var canonicalPath = Path.Combine(root, binding.CanonicalPath.Replace('/', Path.DirectorySeparatorChar));
            var deltaPath = Path.Combine(root, binding.DeltaPath.Replace('/', Path.DirectorySeparatorChar));
            var canonical = ReadRequirementBlocks(root, canonicalPath, isDelta: false)
                .Single(requirement => requirement.Requirement == binding.Requirement);
            var delta = ReadRequirementBlocks(root, deltaPath, isDelta: true)
                .Single(requirement => requirement.Requirement == binding.Requirement);
            canonical.Block.Should().Contain(
                FutureCapabilityRegistryCrossReference,
                $"canonical requirement {binding.Requirement} must resolve the registry path and exact name");
            delta.Block.Should().Be(
                canonical.Block,
                $"the active reshape delta still owns and must match canonical requirement {binding.Requirement}");
        }

        var activeDocumentation = Directory
            .EnumerateFiles(Path.Combine(root, "docs"), "*", SearchOption.AllDirectories)
            .Where(path => ActiveDocumentationExtensions.Contains(
                Path.GetExtension(path),
                StringComparer.OrdinalIgnoreCase))
            .Select(path => new
            {
                Path = RelativePath(root, path),
                Content = NormalizeLineEndings(File.ReadAllText(path))
            })
            .Where(document => !IsImmutableDocumentationPath(document.Path))
            .ToArray();
        foreach (var document in activeDocumentation)
        {
            document.Content.Should().NotContain(
                LegacyFutureCapabilityRegistryHeading,
                $"active document {document.Path} must use the exact cross-tree registry name");
            document.Content.Should().NotContain(
                LegacyFutureCapabilityRegistryAnchor,
                $"active document {document.Path} must not link the retired registry anchor");
        }

        foreach (var guidePath in FutureCapabilityRegistryGuidePaths)
        {
            activeDocumentation
                .Single(document => document.Path == guidePath)
                .Content.Should().Contain(
                    FutureCapabilityRegistryAnchor,
                    $"active guide {guidePath} must link the exact future-capability registry anchor");
        }

        var sourceMap = activeDocumentation
            .Single(document => document.Path == "docs/normative-source-map.md")
            .Content;
        sourceMap.Should().Contain(FutureCapabilityRegistrySourceMapTarget);
        sourceMap.Should().Contain(FutureCapabilityRegistrySectionIdentity);
        sourceMap.Should().NotContain(LegacyFutureCapabilityRegistryMismatchClaim);

        var taskLedger = NormalizeLineEndings(File.ReadAllText(Path.Combine(
            root, HarmonizationTaskLedgerPath.Replace('/', Path.DirectorySeparatorChar))));
        var task = Regex.Match(
            taskLedger,
            @"(?ms)^- \[x\] 6\.6 .*?(?=^## 7\.)",
            RegexOptions.CultureInvariant);
        task.Success.Should().BeTrue("Task 6.6 must retain its completed cross-tree disposition");
        task.Value.Should().Contain(Task66CompletionDecision);
        task.Value.Should().Contain(Task66ReviewCarryForwardDecision);
        task.Value.Should().Contain(Task66PostReviewRemediationDecision);
        task.Value.Should().Contain(Task66SecondPostReviewHardeningDecision);

        var design = NormalizeLineEndings(File.ReadAllText(Path.Combine(
            root, HarmonizationDesignPath.Replace('/', Path.DirectorySeparatorChar))));
        design.Should().Contain(
            Task66DesignDecision,
            "the one-name, split-classification decision must survive active-freeze archival");
        design.Should().Contain(
            Task66PostReviewDesignDecision,
            "the Task 6.6 review remediation decision must survive active-freeze archival");
        design.Should().Contain(
            Task66SecondPostReviewDesignDecision,
            "the Task 6.6 second post-review hardening decision must survive active-freeze archival");

        var remediationArtifact = NormalizeLineEndings(File.ReadAllText(Path.Combine(
            root,
            Task66PostReviewRemediationArtifact.Replace('/', Path.DirectorySeparatorChar))));
        Sha256(remediationArtifact).Should().Be(
            Task66PostReviewRemediationArtifactSha256,
            "the exact Task 6.6 approval and synchronization disclosure must remain immutable");

        var hardeningArtifact = NormalizeLineEndings(File.ReadAllText(Path.Combine(
            root,
            Task66SecondPostReviewHardeningArtifact.Replace('/', Path.DirectorySeparatorChar))));
        Sha256(hardeningArtifact).Should().Be(
            Task66SecondPostReviewHardeningArtifactSha256,
            "the Task 6.6 exact-byte correction and exhaustive hardening record must remain immutable");
    }

    [Fact]
    public void Task71_ActiveGuidesContainNoPositiveRemovedOrDeferredApiCalls()
    {
        var root = FixtureDefinitions.RepositoryRoot();
        var sourcePaths = EnumerateTask71ActiveCorpusSourcePaths(root);
        sourcePaths.Should().Contain(ActiveCorpusRootDocumentPaths);
        sourcePaths.Should().Contain(FutureCapabilityRegistryGuidePaths);
        sourcePaths.Should().Contain(path => path.StartsWith(CanonicalOpenSpecSpecsPathPrefix, StringComparison.Ordinal));
        sourcePaths.Should().Contain(path => path.StartsWith(OpenSpecChangesPathPrefix, StringComparison.Ordinal));

        var sourceRecord = File.ReadAllBytes(Path.Combine(
            root,
            Task71PositiveCallSourceRecord.Replace('/', Path.DirectorySeparatorChar)));
        sourceRecord.Should().HaveCount(Task71PositiveCallSourceRecordBytes);
        sourceRecord.Should().NotContain((byte)'\r');
        sourceRecord.Should().EndWith((byte)'\n');
        sourceRecord.Count(value => value == (byte)'\n').Should().Be(Task71PositiveCallSourceRecordRows);
        var sourceRecordPaths = Encoding.UTF8.GetString(sourceRecord)
            .Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(line => line[..line.IndexOf('\t')])
            .ToArray();
        sourceRecordPaths.Should().OnlyHaveUniqueItems();
        sourceRecordPaths.Should().Equal(
            sourceRecordPaths.Order(StringComparer.Ordinal),
            "the source record must use the documented ordinal path order");
        Sha256(sourceRecord).Should().Be(
            Task71PositiveCallSourceRecordSha256,
            "the exact Task 7.1 source-record rows must reproduce the published aggregate digest");

        var findings = sourcePaths
            .Select(path => new
            {
                Path = path,
                Content = NormalizeLineEndings(OpenSpec24History.ReadAllText(Path.Combine(
                    root,
                    path.Replace('/', Path.DirectorySeparatorChar))))
            })
            .SelectMany(document => PositiveRemovedOrDeferredCallPatterns.SelectMany(pattern =>
                Regex.Matches(
                        document.Content,
                        pattern.Expression,
                        RegexOptions.CultureInvariant)
                    .Select(match =>
                        $"{document.Path}:{GetLineNumber(document.Content, match.Index)}:{pattern.Name}")))
            .Order(StringComparer.Ordinal)
            .ToArray();
        findings.Should().BeEmpty(
            "active guides and contract sources must not teach removed or deferred APIs as callable v1 members");

        foreach (var guidePath in FutureCapabilityRegistryGuidePaths)
        {
            var guide = NormalizeLineEndings(File.ReadAllText(Path.Combine(
                root,
                guidePath.Replace('/', Path.DirectorySeparatorChar))));
            guide.Should().Contain(
                FutureCapabilityRegistryAnchor,
                $"active guide {guidePath} must retain an exact re-entry link rather than a positive how-to");
        }

        var taskLedger = NormalizeLineEndings(File.ReadAllText(Path.Combine(
            root,
            HarmonizationTaskLedgerPath.Replace('/', Path.DirectorySeparatorChar))));
        var task = Regex.Match(
            taskLedger,
            @"(?ms)^- \[x\] 7\.1 .*?(?=^- \[[ xX]\] 7\.2 )",
            RegexOptions.CultureInvariant);
        task.Success.Should().BeTrue("Task 7.1 must retain its completed zero-finding disposition");
        task.Value.Should().Contain(Task71CompletionDecision);
        task.Value.Should().Contain(Task71ReviewRemediationDecision);

        var design = NormalizeLineEndings(File.ReadAllText(Path.Combine(
            root,
            HarmonizationDesignPath.Replace('/', Path.DirectorySeparatorChar))));
        design.Should().Contain(
            Task71DesignDecision,
            "Task 7.1's active-guide and carried review-hardening decision must survive archival");
        design.Should().Contain(
            Task71ReviewRemediationDesignDecision,
            "Task 7.1's rejected-freeze and ordinal-source-record remediation must survive archival");

        var artifact = NormalizeLineEndings(File.ReadAllText(Path.Combine(
            root,
            Task71PositiveCallScanArtifact.Replace('/', Path.DirectorySeparatorChar))));
        Sha256(artifact).Should().Be(
            Task71PositiveCallScanArtifactSha256,
            "the dated Task 7.1 zero-finding rerun must remain immutable");
        artifact.Should().Contain(
            $"`{Task71PositiveCallSourceRecord}`",
            "the dated scan must name the exact companion record it publishes");
    }

    [Fact]
    public void Task72_ArchivedAndReviewRecordsAreImmutableAndNewRecordsAreClassified()
    {
        var root = FixtureDefinitions.RepositoryRoot();
        var fixture = FixtureDefinitions.Read<ImmutableDocumentHistoryFixture>(
            ImmutableDocumentHistoryFixturePath);
        fixture.SchemaVersion.Should().Be(3);
        fixture.RecordFormat.Should().Be(ImmutableDocumentHistoryRecordFormat);
        fixture.Normalization.Should().Be(ImmutableDocumentHistoryNormalization);
        fixture.BaselineCommit.Should().Be(
            ImmutableDocumentHistoryBaselineCommit,
            "the immutable baseline must remain tied to the reviewed Task 7.2 base");
        fixture.MutablePaths
            .Select(entry => (entry.Path, entry.Purpose))
            .Should().Equal(MutableHistoricalDocumentPaths,
                "only the exact active archive index and reusable review template may remain mutable");
        fixture.MutablePaths.Select(entry => entry.Path).Should().OnlyHaveUniqueItems();
        fixture.ActiveFreezeManifestPath.Should().StartWith(
            ImmutableDocumentationPrefixes[1],
            "post-baseline admission must work for any review family through a review-root manifest");

        fixture.BaselineCount.Should().Be(ImmutableDocumentHistoryBaselineCount);
        fixture.Records.Should().HaveCount(fixture.BaselineCount);
        fixture.Records.Select(entry => entry.Path).Should().OnlyHaveUniqueItems();
        fixture.Records.Select(entry => entry.Path).Should().Equal(
            fixture.Records.Select(entry => entry.Path).Order(StringComparer.Ordinal),
            "immutable baseline records must remain in ordinal path order");
        fixture.Records.Should().OnlyContain(entry =>
            ImmutableDocumentationPrefixes.Any(prefix =>
                entry.Path.StartsWith(prefix, StringComparison.Ordinal)));
        fixture.Records.Select(entry => entry.Path).Should().NotIntersectWith(
            fixture.MutablePaths.Select(entry => entry.Path));
        fixture.AppendOnlyRecords.Select(entry => entry.Path).Should().OnlyHaveUniqueItems();
        fixture.AppendOnlyRecords.Select(entry => entry.Path).Should().Equal(
            fixture.AppendOnlyRecords.Select(entry => entry.Path).Order(StringComparer.Ordinal),
            "append-only post-baseline records must remain in ordinal path order");
        fixture.AppendOnlyRecords.Should().OnlyContain(entry =>
            ImmutableDocumentationPrefixes.Any(prefix =>
                entry.Path.StartsWith(prefix, StringComparison.Ordinal)));
        fixture.AppendOnlyRecords.Select(entry => entry.Path).Should().NotIntersectWith(
            fixture.Records.Select(entry => entry.Path));
        fixture.AppendOnlyRecords.Select(entry => entry.Path).Should().NotIntersectWith(
            fixture.MutablePaths.Select(entry => entry.Path));

        var record = string.Join(
            '\n',
            fixture.Records.Select(entry => $"{entry.Path}\t{entry.Bytes}\t{entry.Sha256}")) + "\n";
        var recordBytes = Encoding.UTF8.GetBytes(record);
        recordBytes.Should().HaveCount(fixture.BaselineBytes);
        recordBytes.Should().HaveCount(ImmutableDocumentHistoryBaselineBytes);
        Sha256(recordBytes).Should().Be(fixture.BaselineSha256.ToLowerInvariant());
        Sha256(recordBytes).Should().Be(
            ImmutableDocumentHistoryBaselineSha256,
            "fixture-only rehashing must not rewrite the immutable Task 7.2 baseline");

        var committedBaselinePaths = ReadHistoricalDocumentPaths(root, fixture.BaselineCommit);
        fixture.Records.Select(entry => entry.Path).Should().Equal(
            committedBaselinePaths,
            "the baseline must enumerate the exact historical files committed at the reviewed base");

        foreach (var entry in fixture.Records)
        {
            var committedBytes = NormalizeHistoricalDocumentBytes(ReadGitBlob(
                root,
                fixture.BaselineCommit,
                entry.Path));
            committedBytes.Should().HaveCount(
                entry.Bytes,
                $"{entry.Path} must retain its LF-normalized committed baseline length");
            Sha256(committedBytes).Should().Be(
                entry.Sha256.ToLowerInvariant(),
                $"{entry.Path} must reproduce from the committed Task 7.2 baseline");

            var worktreeBytes = NormalizeHistoricalDocumentBytes(File.ReadAllBytes(Path.Combine(
                root,
                entry.Path.Replace('/', Path.DirectorySeparatorChar))));
            worktreeBytes.Should().HaveCount(
                entry.Bytes,
                $"{entry.Path} must retain its checkout-independent normalized length");
            Sha256(worktreeBytes).Should().Be(
                entry.Sha256.ToLowerInvariant(),
                $"{entry.Path} is immutable; line-ending transforms are ignored, content changes are not");
        }

        ValidateHistoricalAdditionSemantics();
        ValidateAppendOnlyHistoricalRecords(root, fixture);

        var discoveredPaths = ImmutableDocumentationPrefixes
            .SelectMany(prefix => Directory.EnumerateFiles(
                Path.Combine(root, prefix.TrimEnd('/').Replace('/', Path.DirectorySeparatorChar)),
                "*",
                SearchOption.AllDirectories))
            .Select(path => RelativePath(root, path))
            .Order(StringComparer.Ordinal)
            .ToArray();
        var classifiedPaths = fixture.Records.Select(entry => entry.Path)
            .Concat(fixture.AppendOnlyRecords.Select(entry => entry.Path))
            .Concat(fixture.MutablePaths.Select(entry => entry.Path))
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToArray();
        classifiedPaths.Should().Equal(
            discoveredPaths,
            "every historical document must be baseline, a universal append-only post-baseline record, or one exact mutable surface");

        fixture.MutablePaths.Should().OnlyContain(entry => File.Exists(Path.Combine(
            root,
            entry.Path.Replace('/', Path.DirectorySeparatorChar))));

        var taskLedger = NormalizeLineEndings(File.ReadAllText(Path.Combine(
            root,
            HarmonizationTaskLedgerPath.Replace('/', Path.DirectorySeparatorChar))));
        var task = Regex.Match(
            taskLedger,
            @"(?ms)^- \[x\] 7\.2 .*?(?=^- \[[ xX]\] 7\.3 )",
            RegexOptions.CultureInvariant);
        task.Success.Should().BeTrue("Task 7.2 must retain its completed immutable-history decision");
        task.Value.Should().Contain(Task72CompletionDecision);
        taskLedger.Should().Contain(
            Task77ArchiveProvenanceDecision,
            "Task 7.7 must not authorize relocation before a reviewed tombstone mechanism exists");

        var design = NormalizeLineEndings(File.ReadAllText(Path.Combine(
            root,
            HarmonizationDesignPath.Replace('/', Path.DirectorySeparatorChar))));
        design.Should().Contain(
            Task72DesignDecision,
            "Task 7.2's immutable-history classification decision must survive archival");
        design.Should().Contain(
            Task72ValidationRemediationDecision,
            "Task 7.2's validation-detected terminal-signal correction must survive archival");

        var archiveIndexPath = fixture.MutablePaths.Single(entry =>
            entry.Purpose == "active archive index").Path;
        var archiveIndex = NormalizeLineEndings(File.ReadAllText(Path.Combine(
            root,
            archiveIndexPath.Replace('/', Path.DirectorySeparatorChar))));
        archiveIndex.Should().Contain(
            Task72ArchiveIndexDecision,
            "the mutable archive index must direct corrections into new dated superseding records");
        ValidateTask77ArchiveProvenance(root, fixture, taskLedger, design, archiveIndex);
    }

    private static void ValidateTask77ArchiveProvenance(
        string root,
        ImmutableDocumentHistoryFixture fixture,
        string taskLedger,
        string design,
        string archiveIndex)
    {
        var recordPath = Path.Combine(root, Task77ArchiveRecord.Replace('/', Path.DirectorySeparatorChar));
        var recordBytes = NormalizeHistoricalDocumentBytes(File.ReadAllBytes(recordPath));
        Sha256(recordBytes).Should().Be(Task77ArchiveRecordSha256,
            "the dated Task 7.7 predecessor record must remain byte-exact");
        var cataloguedRecord = fixture.AppendOnlyRecords.Single(entry => entry.Path == Task77ArchiveRecord);
        cataloguedRecord.Bytes.Should().Be(recordBytes.Length);
        cataloguedRecord.Sha256.Should().Be(Task77ArchiveRecordSha256);
        var record = NormalizeLineEndings(Encoding.UTF8.GetString(recordBytes));
        record.Should().ContainAll(
            Task77Predecessor,
            Task77PredecessorCommit,
            Task77MoveCommit,
            Task77ArchivedPrompt,
            "R097",
            "The four changed lines");

        var parent = RunGit(root, "rev-parse", $"{Task77MoveCommit}^");
        parent.ExitCode.Should().Be(0);
        parent.StandardOutput.Trim().Should().Be(Task77PredecessorCommit);
        var predecessorBlob = RunGit(root, "rev-parse", $"{Task77PredecessorCommit}:{Task77Predecessor}");
        predecessorBlob.ExitCode.Should().Be(0);
        predecessorBlob.StandardOutput.Trim().Should().Be("b60942bef28dcd5b58c5027ab92d821d2ebd6d5c");
        var archivedBlob = RunGit(root, "rev-parse", $"{Task77MoveCommit}:{Task77ArchivedPrompt}");
        archivedBlob.ExitCode.Should().Be(0);
        archivedBlob.StandardOutput.Trim().Should().Be("d9d509cf8ca8ae17e8850d057638f7fa1de07820");
        var rename = RunGit(root, "diff", "--find-renames=50%", "--name-status",
            Task77PredecessorCommit, Task77MoveCommit, "--", Task77Predecessor, Task77ArchivedPrompt);
        rename.ExitCode.Should().Be(0);
        NormalizeLineEndings(rename.StandardOutput).TrimEnd().Should().Be(
            $"R097\t{Task77Predecessor}\t{Task77ArchivedPrompt}");
        var predecessorBytes = ReadGitBlob(root, Task77PredecessorCommit, Task77Predecessor);
        predecessorBytes.Length.Should().Be(14526);
        Sha256(predecessorBytes).Should().Be(
            "14c07da02a867247ac04204f9bd3ef137771d70b9196a769b9562d186a0ff556");
        var archivedBytes = ReadGitBlob(root, Task77MoveCommit, Task77ArchivedPrompt);
        archivedBytes.Length.Should().Be(14538);
        Sha256(archivedBytes).Should().Be(
            "80ea80cf3ca951bd7481f1066103472216a8a644787929714570f733eb0db0aa");
        File.Exists(Path.Combine(root, Task77Predecessor.Replace('/', Path.DirectorySeparatorChar)))
            .Should().BeFalse("the old prompt path was moved at the recorded commit");
        var currentArchivedBlob = RunGit(root, "rev-parse", $"HEAD:{Task77ArchivedPrompt}");
        currentArchivedBlob.ExitCode.Should().Be(0);
        currentArchivedBlob.StandardOutput.Trim().Should().Be(archivedBlob.StandardOutput.Trim(),
            "the committed archived prompt must remain byte-identical to the move-commit blob");
        NormalizeHistoricalDocumentBytes(File.ReadAllBytes(Path.Combine(
                root, Task77ArchivedPrompt.Replace('/', Path.DirectorySeparatorChar))))
            .Should().Equal(NormalizeHistoricalDocumentBytes(archivedBytes),
                "checkout line-ending conversion must not change the protected archived prompt's content");

        var task = Regex.Match(taskLedger, @"(?ms)^- \[x\] 7\.7 .*?(?=^## 8\.)",
            RegexOptions.CultureInvariant);
        task.Success.Should().BeTrue("Task 7.7 must be completed only with exact move evidence");
        task.Value.Should().Contain(Task77PredecessorCommit).And.Contain(Task77MoveCommit)
            .And.Contain("No existing protected path was changed or relocated.");
        design.Should().Contain("Task 7.7 resolves the Phase-0 kickoff prompt move with a new immutable archive provenance record.");
        archiveIndex.Should().Contain(
            $"| `{Task77Predecessor}` | [Archived kickoff prompt]" +
            "(plans/developer-facing-interface-phase-00-kickoff-prompt-2026-07-15.md) and its " +
            "[exact move provenance]" +
            "(plans/developer-facing-interface-phase-00-kickoff-archive-provenance-2026-09-23.md) |",
            "the old-path routing key and both exact targets must remain bound together");
    }

    [Fact]
    public void Task73_ActiveDocumentationMatchesTheApprovedSection7BContract()
    {
        var root = FixtureDefinitions.RepositoryRoot();
        Task73ActiveDocumentationPaths.Should().HaveCount(22);
        Task73ActiveDocumentationPaths.Should().OnlyHaveUniqueItems();
        Task73ActiveDocumentationPaths.Should().Equal(
            Task73ActiveDocumentationPaths.Order(StringComparer.Ordinal));

        var sweep = NormalizeLineEndings(File.ReadAllText(Path.Combine(
            root,
            Task73SourceSweepArtifact.Replace('/', Path.DirectorySeparatorChar))));
        foreach (var path in Task73ActiveDocumentationPaths)
        {
            File.Exists(Path.Combine(root, path.Replace('/', Path.DirectorySeparatorChar)))
                .Should().BeTrue($"Task 7.3 source '{path}' must remain present");
            sweep.Should().Contain($"`{path}`",
                $"Task 7.3 source '{path}' must derive from the Task 3.1 sweep");
        }

        Task73ActiveDocumentationPaths.Should().NotContain("docs/orleans-engine/README.md");
        sweep.Should().Contain("`docs/orleans-engine/README.md`",
            "Task 7.4 must retain ownership of the separate Orleans finding");

        var documents = Task73ActiveDocumentationPaths.ToDictionary(
            path => path,
            path => RuntimeCorrectnessDeclarationGuards.BeforeSynchronization(root, path,
                NormalizeLineEndings(File.ReadAllText(Path.Combine(root, path)))),
            StringComparer.Ordinal);
        var corpusGuardSource = NormalizeLineEndings(File.ReadAllText(Path.Combine(
            root,
            "tests",
            "OrcaCore.DeveloperSurface.Guards",
            "OpenSpecCorpusGuards.cs")));
        Regex.Matches(
                corpusGuardSource,
                @"Trait\(""AC"",\s*""(?:AC|JS-AC|DR-AC)-\d{3}""\)",
                RegexOptions.CultureInvariant)
            .Should().BeEmpty(
                "the Markdown corpus guard must not satisfy product acceptance coverage with AC traits");
        var staleClaims = new[]
        {
            "IWorkflowEventClient",
            "NoActiveWait",
            "Definition-targeted fanout is deferred",
            "Definition fanout is deferred",
            "Workflow-authored `Publish` is deferred",
            "two event routes",
            "two first-release routing",
            "EventDeliveryStatus",
            "EventDeliveryResult",
            "DeliverToInstanceAsync",
            "event delivery returns `InstanceTerminal`",
            "pending Section 7B",
            "Section 7B is a proposal"
        };
        foreach (var (path, content) in documents)
        {
            foreach (var staleClaim in staleClaims)
            {
                content.Should().NotContain(staleClaim,
                    $"Task 7.3 source '{path}' must not retain stale Section 7B claim '{staleClaim}'");
            }
        }

        var eventRequirements = documents["docs/specs/05-requirements-events-waits-timers.md"];
        eventRequirements.Should().ContainAll(
            "a globally unique caller-created `EventId`, required `CorrelationId`",
            "### EV-010 Four self-routing durable routes",
            "### EV-030 Durable pre-wait acceptance is retained",
            "### EV-031 Global identity before routing, per-target fanout ownership",
            "leaves the wait `Active` and the accepted record re-matchable",
            "### EV-045 Static and dynamic wait authoring",
            "### EV-060 Publish uses the transactional outbox",
            "IWorkflowEventDispatcher.DispatchAsync(WorkflowOutboundEvent, CancellationToken)");

        var durableRequirements = Regex.Replace(
            documents["docs/specs/06-requirements-durable-execution.md"],
            @"\s+",
            " ");
        durableRequirements.Should().Contain(
            "The application receives the exact `WorkflowEventAcceptanceResult` from EV-012");
        durableRequirements.Should().NotContain("EventDeliveryResult");

        var acceptance = Regex.Replace(
            documents["docs/specs/12-acceptance-criteria.md"],
            @"\s+",
            " ");
        acceptance.Should().ContainAll(
            "AC-104",
            "AC-108",
            "StepAttemptTimeoutException",
            "leaves the wait `Active` and the accepted record re-matchable",
            "AC-116",
            "`DirectInstanceTerminal`, `StartConflict`",
            "dynamic `StepResult.WaitForEvent`",
            "regardless of its default collation",
            "AC-118",
            "AC-119",
            "AC-120",
            "direct, correlation, definition-fanout, and start-or-deliver",
            "direct durable event ingress returns `Rejected(DirectInstanceTerminal)`");
        acceptance.Should().NotContain("event delivery returns `InstanceTerminal`");

        var management = Regex.Replace(
            documents["docs/specs/09-requirements-management-operations.md"],
            @"\s+",
            " ");
        management.Should().Contain(
            "active waits by definition/event name, stuck instances by definition, and provider-authoritative pressure");
        management.Should().NotContain(
            "age groups",
            "MG-030 must describe only the grouped and pressure values returned by IWorkflowOperationalStore");

        var providerModel = Regex.Replace(
            documents["docs/specs/10-provider-model-and-extensibility.md"],
            @"\s+",
            " ");
        providerModel.Should().ContainAll(
            "`OrcaCore.Engine.Ephemeral` owns `OrcaCore.Hosting.OrcaCoreEphemeralEngineServiceCollectionExtensions`",
            "`OrcaCore.Durable.Hosting` owns `OrcaCore.Hosting.OrcaCoreDurableEngineServiceCollectionExtensions`, " +
            "the durable builder, `IWorkflowEventIngress`, and `IWorkflowEventDispatcher`",
            "Provider and DAG extensions remain in their owning package-specific classes; " +
            "no public extension class is split across assemblies.",
            "the application registers its implementation, and the durable engine consumes it");
        Regex.Replace(documents["docs/specs/16-requirements-durable-driver.md"], @"\s+", " ").Should().Contain(
            "the application registers its implementation and the engine consumes it");
        Regex.Replace(documents["docs/production-readiness.md"], @"\s+", " ").Should().Contain(
            "the application registers an `IWorkflowEventDispatcher` implementation");

        var joined = string.Join('\n', documents.Values);
        joined.Should().ContainAll(
            "IWorkflowEventIngress",
            "WorkflowEventAcceptanceResult",
            "IWorkflowEventDispatcher",
            "orcacore-json-v1",
            "IWorkflowOperationalStore",
            "IWorkflowProviderMaintenanceStore",
            "AddOrcaCoreSqlServerDurableProvider");

        var artifact = NormalizeLineEndings(File.ReadAllText(Path.Combine(
            root,
            Task73DocumentationArtifact.Replace('/', Path.DirectorySeparatorChar))));
        Sha256(artifact).Should().Be(Task73DocumentationArtifactSha256);
        Regex.Replace(artifact, @"\s+", " ").Should().Contain(Task73PinRefreshDecision);
        var artifactRows = Regex.Matches(
                artifact,
                @"(?m)^\| (\d+) \| `([^`]+)` \| `([0-9a-f]{64})` \|$",
                RegexOptions.CultureInvariant)
            .Select(match => new
            {
                Number = int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture),
                Path = match.Groups[2].Value,
                Sha256 = match.Groups[3].Value
            })
            .ToArray();
        artifactRows.Select(row => row.Number).Should().Equal(Enumerable.Range(1, 22));
        artifactRows.Select(row => row.Path).Should().Equal(Task73ActiveDocumentationPaths);
        foreach (var row in artifactRows)
        {
            Sha256(documents[row.Path]).Should().Be(
                row.Sha256,
                $"Task 7.3 source '{row.Path}' must remain byte-equivalent after LF normalization");
        }

        var ledger = NormalizeLineEndings(File.ReadAllText(Path.Combine(
            root,
            HarmonizationTaskLedgerPath.Replace('/', Path.DirectorySeparatorChar))));
        var task = Regex.Match(
            ledger,
            @"(?ms)^- \[x\] 7\.3 .*?(?=^- \[[ xX]\] 7\.4 )",
            RegexOptions.CultureInvariant);
        task.Success.Should().BeTrue("Task 7.3 must retain its completed 22-source disposition");
        Regex.Replace(task.Value, @"\s+", " ").Should().Contain(Task73CompletionDecision);
        Regex.Replace(task.Value, @"\s+", " ").Should().Contain(Task73VocabularyRemediationDecision);
        Regex.Replace(task.Value, @"\s+", " ").Should().Contain(Task73PinRefreshDecision);
        task.Value.Should().Contain($"`{Task73DocumentationArtifact}`");

        var design = NormalizeLineEndings(File.ReadAllText(Path.Combine(
            root,
            HarmonizationDesignPath.Replace('/', Path.DirectorySeparatorChar))));
        Regex.Replace(design, @"\s+", " ").Should().Contain(Task73PinRefreshDecision);
        Regex.Replace(design, @"\s+", " ").Should().Contain(
            "Task 7.5 review remediation corrects the two remaining legacy event-result statements in DU-055 and " +
            "AC-005 and refreshes only their Task 7.3 source rows plus the guard-owned artifact digest.");
        Regex.Replace(design, @"\s+", " ").Should().Contain(ApprovalHistoryDecision);
    }

    [Fact]
    public void Task74_OrleansFutureBoundaryIsSingularCurrentAndArchivePinned()
    {
        var root = FixtureDefinitions.RepositoryRoot();
        var activeRoot = Path.Combine(root, "docs", "orleans-engine");
        var activePaths = Directory
            .EnumerateFiles(activeRoot, "*", SearchOption.AllDirectories)
            .Select(path => Path.GetRelativePath(root, path).Replace('\\', '/'))
            .Order(StringComparer.Ordinal)
            .ToArray();
        activePaths.Should().Equal(
            [Task74ActiveBoundaryPath],
            "the repository keeps one active Orleans future-hosting boundary note");

        var activeBoundary = NormalizeLineEndings(File.ReadAllText(Path.Combine(
            root,
            Task74ActiveBoundaryPath.Replace('/', Path.DirectorySeparatorChar))));
        Sha256(activeBoundary).Should().Be(Task74ActiveBoundarySha256);
        Regex.Replace(activeBoundary, @"\s+", " ").Should().ContainAll(
            "new OpenSpec change and independent approval",
            "single ordinary `Wait` remains cold-capable",
            "caller-created globally unique `EventId` values",
            "direct, correlation, definition-fanout, and start-or-deliver routes",
            "retained pre-wait acceptance",
            "source acknowledgement only after `Accepted` or `Duplicate`",
            "authored `Publish` commits a workflow-event outbox record atomically",
            "application-registered `IWorkflowEventDispatcher`",
            "continuation records remain runtime-internal",
            "fixed `orcacore-json-v1` codec",
            "`OrcaCore.Engine.Durable` retains interpreter/runtime ownership",
            "`OrcaCore.Durable.Hosting` retains durable hosting, ingress, and dispatcher-port ownership",
            "each durable provider package retains its own storage registration",
            "an Orleans adapter may host reviewed durable seams and own only Orleans-specific activation, transport, and lifecycle integration",
            "must not expose internal aggregate, interpreter, command-processor, compiled-plan, or provider implementation types as public seams",
            "mutually exclusive with another engine owner",
            "Create and independently approve a new OpenSpec change before adding projects, package references, migrations, or implementation tasks",
            "future-capability registry",
            "../archive/plans/orleans-engine-pre-v1/README.md");
        activeBoundary.Should().NotContain(
            "NoActiveWait",
            "the active Orleans note must not revive the superseded non-buffering delivery claim");
        activeBoundary.Should().NotContain(
            "exactly the instance and correlation routes",
            "the active Orleans note must retain the complete four-route ingress union");

        var immutableFixture = FixtureDefinitions.Read<ImmutableDocumentHistoryFixture>(
            ImmutableDocumentHistoryFixturePath);
        var archivePrefix = ImmutableDocumentationPrefixes[0] + Task74ArchiveRelativeRoot;
        var archiveRows = immutableFixture.Records
            .Where(entry => entry.Path.StartsWith(archivePrefix, StringComparison.Ordinal))
            .Select(entry => new
            {
                Path = entry.Path[archivePrefix.Length..],
                entry.Bytes,
                Sha256 = entry.Sha256.ToLowerInvariant()
            })
            .OrderBy(row => row.Path, StringComparer.Ordinal)
            .ToArray();
        archiveRows.Should().HaveCount(Task74ArchiveFileCount);
        var archiveDiskRoot = Path.Combine(
            root,
            archivePrefix.Replace('/', Path.DirectorySeparatorChar));
        var archiveDiskRows = Directory
            .EnumerateFiles(archiveDiskRoot, "*", SearchOption.AllDirectories)
            .Select(path =>
            {
                var bytes = NormalizeHistoricalDocumentBytes(File.ReadAllBytes(path));
                return new
                {
                    Path = Path.GetRelativePath(archiveDiskRoot, path).Replace('\\', '/'),
                    Bytes = bytes.Length,
                    Sha256 = Sha256(bytes)
                };
            })
            .OrderBy(row => row.Path, StringComparer.Ordinal)
            .ToArray();
        archiveDiskRows
            .Select(row => $"{row.Path}\t{row.Bytes}\t{row.Sha256}")
            .Should()
            .Equal(
                archiveRows.Select(row => $"{row.Path}\t{row.Bytes}\t{row.Sha256}"),
                "Task 7.4 must derive the immutable Orleans inventory from disk as well as the history fixture");
        var archiveRecord = string.Join(
            '\n',
            archiveRows.Select(row => $"{row.Path}\t{row.Bytes}\t{row.Sha256}")) + "\n";
        Encoding.UTF8.GetByteCount(archiveRecord).Should().Be(Task74ArchiveRecordBytes);
        Sha256(archiveRecord).Should().Be(
            Task74ArchiveRecordSha256,
            "the immutable-history baseline must retain the complete superseded Orleans plan");

        var artifact = NormalizeLineEndings(File.ReadAllText(Path.Combine(
            root,
            Task74DocumentationArtifact.Replace('/', Path.DirectorySeparatorChar))));
        Sha256(artifact).Should().Be(
            Task74DocumentationArtifactSha256,
            "Task 7.4's reconciliation evidence must remain immutable");
        var artifactRows = Regex.Matches(
                artifact,
                @"(?m)^\| `([^`]+)` \| ([0-9,]+) \| `([0-9a-f]{64})` \|$",
                RegexOptions.CultureInvariant)
            .Select(match => new
            {
                Path = match.Groups[1].Value,
                Bytes = int.Parse(
                    match.Groups[2].Value.Replace(",", string.Empty, StringComparison.Ordinal),
                    CultureInfo.InvariantCulture),
                Sha256 = match.Groups[3].Value
            })
            .ToArray();
        artifactRows.Should().HaveCount(Task74ArchiveFileCount);
        artifactRows
            .Select(row => $"{row.Path}\t{row.Bytes}\t{row.Sha256}")
            .Should()
            .Equal(archiveRows.Select(row => $"{row.Path}\t{row.Bytes}\t{row.Sha256}"));
        artifact.Should().Contain(Task74ActiveBoundarySha256);
        artifact.Should().Contain(Task74ArchiveRecordSha256);

        var sweep = NormalizeLineEndings(File.ReadAllText(Path.Combine(
            root,
            Task73SourceSweepArtifact.Replace('/', Path.DirectorySeparatorChar))));
        sweep.Should().Contain(
            $"`{Task74ActiveBoundaryPath}`",
            "Task 7.4 must close the Orleans finding recorded by Task 3.1");

        var ledger = NormalizeLineEndings(File.ReadAllText(Path.Combine(
            root,
            HarmonizationTaskLedgerPath.Replace('/', Path.DirectorySeparatorChar))));
        var task = Regex.Match(
            ledger,
            @"(?ms)^- \[x\] 7\.4 .*?(?=^- \[[ xX]\] 7\.5 )",
            RegexOptions.CultureInvariant);
        task.Success.Should().BeTrue("Task 7.4 must retain its completed disposition");
        task.Value.Should().Contain($"`{Task74DocumentationArtifact}`");
        Regex.Replace(task.Value, @"\s+", " ").Should().ContainAll(
            "single active future-hosting boundary note",
            "25-file superseded plan remains byte-unchanged",
            "new independently approved OpenSpec change");
        Regex.Replace(task.Value, @"\s+", " ").Should().Contain(Task74ReviewRemediationDecision);

        var orleansTaskOwners = Directory
            .EnumerateFiles(
                Path.Combine(root, "openspec", "changes"),
                "tasks.md",
                SearchOption.AllDirectories)
            .SelectMany(path => Regex.Matches(
                    NormalizeLineEndings(File.ReadAllText(path)),
                    @"(?ms)^- \[[ xX]\] ([0-9]+(?:\.[0-9a-z]+)?) .*?(?=^- \[[ xX]\] |\z)",
                    RegexOptions.CultureInvariant)
                .Where(match => match.Value.Contains("Orleans", StringComparison.OrdinalIgnoreCase))
                .Select(match =>
                    $"{Path.GetFileName(Path.GetDirectoryName(path))}:{match.Groups[1].Value}"))
            .Order(StringComparer.Ordinal)
            .ToArray();
        orleansTaskOwners.Should().Equal(
            [
                "harmonize-downstream-capability-specs:7.3",
                "harmonize-downstream-capability-specs:7.4"
            ],
            "no active task ledger may add Orleans implementation work without a new approved change");

        var design = Regex.Replace(
            NormalizeLineEndings(File.ReadAllText(Path.Combine(
                root,
                HarmonizationDesignPath.Replace('/', Path.DirectorySeparatorChar)))),
            @"\s+",
            " ");
        design.Should().ContainAll(
            "Task 7.4 retains one active Orleans future-hosting boundary",
            "25-file superseded plan remains immutable",
            "new independently approved OpenSpec change");
        design.Should().Contain(Task74DesignReviewRemediationDecision);
    }

    [Fact]
    public void Task75_ActiveTreeRejectsRemovedDeferredCallsAndStaleSection7BClaims()
    {
        var root = FixtureDefinitions.RepositoryRoot();
        var sourcePaths = EnumerateTask71ActiveCorpusSourcePaths(root);
        sourcePaths.Should().NotContain(path => IsImmutableDocumentationPath(path));
        sourcePaths.Should().Contain(Task75InitialStaleNegativePaths);

        var initialFixture = NormalizeLineEndings(File.ReadAllText(Path.Combine(
            root,
            Task73SourceSweepArtifact.Replace('/', Path.DirectorySeparatorChar))));
        Sha256(initialFixture).Should().Be(
            Task75InitialFixtureSha256,
            "Task 7.5's initial complete classification fixture must not be coherently rewritten");
        var fixturePaths = Regex.Matches(
                initialFixture,
                @"(?m)^\d+\. `([^`]+)`$",
                RegexOptions.CultureInvariant)
            .Select(match => match.Groups[1].Value)
            .ToArray();
        fixturePaths.Should().Equal(Task75InitialStaleNegativePaths);

        var historicalFindings = new List<string>();
        foreach (var path in Task75InitialStaleNegativePaths)
        {
            var historical = NormalizeLineEndings(Encoding.UTF8.GetString(ReadGitBlob(
                root,
                Task75InitialFixtureCommit,
                path)));
            var pathFindings = FindTask75StaleNegativeClaims(path, historical);
            pathFindings.Should().NotBeEmpty(
                $"the Task 3.1 fixture path '{path}' must prove the recurring classifier covers its original stale claim");
            historicalFindings.AddRange(pathFindings);
        }

        var documents = sourcePaths.ToDictionary(
            path => path,
            path => NormalizeLineEndings(OpenSpec24History.ReadAllText(Path.Combine(
                root,
                path.Replace('/', Path.DirectorySeparatorChar)))),
            StringComparer.Ordinal);
        var positiveFindings = documents
            .SelectMany(document => PositiveRemovedOrDeferredCallPatterns.SelectMany(pattern =>
                Regex.Matches(
                        document.Value,
                        pattern.Expression,
                        RegexOptions.CultureInvariant)
                    .Select(match =>
                        $"{document.Key}:{GetLineNumber(document.Value, match.Index)}:{pattern.Name}")))
            .Order(StringComparer.Ordinal)
            .ToArray();
        positiveFindings.Should().BeEmpty(
            "the recurring active-tree gate must retain Task 7.1's zero positive removed/deferred calls");

        var staleFindings = documents
            .SelectMany(document => FindTask75StaleNegativeClaims(document.Key, document.Value))
            .Order(StringComparer.Ordinal)
            .ToArray();
        staleFindings.Should().BeEmpty(
            "approved Section 7B ingress, buffering, fanout, publish, dispatcher, and status behavior must not regress to stale guidance");

        var artifact = NormalizeLineEndings(File.ReadAllText(Path.Combine(
            root,
            Task75DocumentationArtifact.Replace('/', Path.DirectorySeparatorChar))));
        Sha256(artifact).Should().Be(
            Task75DocumentationArtifactSha256,
            "Task 7.5's zero-finding evidence must remain guard-source pinned");
        var recordedHistoricalFindings = Regex.Matches(
                artifact,
                @"(?m)^HISTORICAL\t([^\t]+)\t([0-9]+)\t([^\r\n]+)$",
                RegexOptions.CultureInvariant)
            .Select(match =>
                $"{match.Groups[1].Value}:{match.Groups[2].Value}:{match.Groups[3].Value}")
            .Order(StringComparer.Ordinal)
            .ToArray();
        recordedHistoricalFindings.Should().Equal(
            historicalFindings.Order(StringComparer.Ordinal),
            "the Task 3.1 replay must pin every historical path, line, and classifier rather than one finding per file");
        var classifierCatalog = string.Join(
            '\n',
            StaleSection7BClaimPatterns.Select(pattern => $"{pattern.Name}\t{pattern.Expression}")) + "\n";
        Sha256(classifierCatalog).Should().Be(
            Task75ClassifierCatalogSha256,
            "retiring a stale-claim classifier requires an explicit guard-source catalog decision");
        recordedHistoricalFindings
            .Select(finding => finding[(finding.LastIndexOf(':') + 1)..])
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .Should()
            .Equal(StaleSection7BClaimPatterns
                .Select(pattern => pattern.Name)
                .Order(StringComparer.Ordinal));
        var naturalLanguageRegressions = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["Fanout to every instance of a definition is not supported in v1."] = "deferred definition fanout",
            ["Definition fanout is not supported."] = "deferred definition fanout",
            ["Section 7B is not yet approved."] = "unapproved Section 7B",
            ["Section 7B has not been approved yet."] = "unapproved Section 7B",
            ["Events that arrive before a wait exists are dropped and must be redelivered."] =
                "non-buffering pre-wait delivery",
            ["The durable engine does not buffer events before a wait exists."] =
                "non-buffering pre-wait delivery",
            ["Publishing events from a workflow is not available in v1."] = "deferred durable publish",
            ["The engine supports instance and correlation delivery only."] = "two-route ingress"
        };
        var naturalLanguageRegressionCatalog = string.Join(
            '\n',
            naturalLanguageRegressions
                .OrderBy(regression => regression.Key, StringComparer.Ordinal)
                .Select(regression => $"{regression.Key}\t{regression.Value}")) + "\n";
        Sha256(naturalLanguageRegressionCatalog).Should().Be(
            Task75NaturalLanguageRegressionCatalogSha256,
            "all eight reviewed natural-language regressions and their expected classifiers must remain exact");
        foreach (var regression in naturalLanguageRegressions)
        {
            FindTask75StaleNegativeClaims("synthetic.md", regression.Key)
                .Should().ContainSingle(finding => finding.EndsWith($":{regression.Value}", StringComparison.Ordinal));
        }
        artifact.Should().ContainAll(
            $"`{Task73SourceSweepArtifact}`",
            $"`{Task75InitialFixtureCommit}`",
            "23 initial stale-negative sources",
            "Checkpoint snapshot: 86 evolving active contract sources",
            "0 positive removed/deferred calls",
            "0 stale Section 7B claims");

        var remediationArtifact = NormalizeLineEndings(File.ReadAllText(Path.Combine(
            root,
            Task7475ReviewRemediationArtifact.Replace('/', Path.DirectorySeparatorChar))));
        Sha256(remediationArtifact).Should().Be(Task7475ReviewRemediationArtifactSha256);
        remediationArtifact.Should().ContainAll(
            "LLL-1 — exact historical classifier replay",
            "MMM-1 — current event vocabulary",
            "NNN-1 — review observations",
            "does not authorize a checkpoint");
        var postReviewHardeningArtifact = NormalizeLineEndings(File.ReadAllText(Path.Combine(
            root,
            Task75PostReviewHardeningArtifact.Replace('/', Path.DirectorySeparatorChar))));
        Sha256(postReviewHardeningArtifact).Should().Be(Task75PostReviewHardeningArtifactSha256);
        postReviewHardeningArtifact.Should().ContainAll(
            "OOO-1",
            Task75ClassifierCatalogSha256,
            Task75NaturalLanguageRegressionCatalogSha256,
            "all eight reviewed forms");

        var ledger = NormalizeLineEndings(File.ReadAllText(Path.Combine(
            root,
            HarmonizationTaskLedgerPath.Replace('/', Path.DirectorySeparatorChar))));
        var task = Regex.Match(
            ledger,
            @"(?ms)^- \[x\] 7\.5 .*?(?=^- \[[ xX]\] 7\.6 )",
            RegexOptions.CultureInvariant);
        task.Success.Should().BeTrue("Task 7.5 must retain its completed recurring-gate disposition");
        Regex.Replace(task.Value, @"\s+", " ").Should().Contain(Task75CompletionDecision);
        Regex.Replace(task.Value, @"\s+", " ").Should().Contain(Task75ReviewRemediationDecision);
        Regex.Replace(task.Value, @"\s+", " ").Should().Contain(Task75PostReviewHardeningDecision);
        task.Value.Should().Contain($"`{Task75DocumentationArtifact}`");
        task.Value.Should().Contain($"`{Task7475ReviewRemediationArtifact}`");
        task.Value.Should().Contain($"`{Task75PostReviewHardeningArtifact}`");

        var design = NormalizeLineEndings(File.ReadAllText(Path.Combine(
            root,
            HarmonizationDesignPath.Replace('/', Path.DirectorySeparatorChar))));
        design.Should().Contain(
            Task75DesignDecision,
            "Task 7.5's evolving-scope, immutable-exclusion, and historical-fixture decision must survive archival");
        Regex.Replace(design, @"\s+", " ").Should().Contain(Task75DesignReviewRemediationDecision);
        design.Should().Contain(Task75DesignPostReviewHardeningDecision);
        design.Should().Contain(Path.GetFileName(Task7475ReviewRemediationArtifact));
    }

    private static string[] FindTask75StaleNegativeClaims(string path, string content)
    {
        var findings = new List<string>();
        foreach (var pattern in StaleSection7BClaimPatterns)
        {
            foreach (Match match in Regex.Matches(
                         content,
                         pattern.Expression,
                         RegexOptions.CultureInvariant))
            {
                var lineStart = content.LastIndexOf('\n', Math.Max(0, match.Index - 1)) + 1;
                var lineEnd = content.IndexOf('\n', match.Index + match.Length);
                var evidence = content[lineStart..(lineEnd < 0 ? content.Length : lineEnd)];
                if (Task75HistoricalContextExpressions.Any(expression =>
                        Regex.IsMatch(evidence, expression, RegexOptions.CultureInvariant)))
                {
                    continue;
                }

                findings.Add($"{path}:{GetLineNumber(content, match.Index)}:{pattern.Name}");
            }
        }

        return findings
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToArray();
    }

    private static string[] ReadHistoricalDocumentPaths(string root, string commit)
    {
        var result = RunGit(
            root,
            "ls-tree",
            "-r",
            "--name-only",
            commit,
            "--",
            ImmutableDocumentationPrefixes[0].TrimEnd('/'),
            ImmutableDocumentationPrefixes[1].TrimEnd('/'));
        result.ExitCode.Should().Be(0, result.StandardError);
        return NormalizeLineEndings(result.StandardOutput)
            .Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Except(MutableHistoricalDocumentPaths.Select(entry => entry.Path), StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToArray();
    }

    private static byte[] NormalizeHistoricalDocumentBytes(byte[] content)
    {
        using var normalized = new MemoryStream(content.Length);
        for (var index = 0; index < content.Length; index++)
        {
            if (content[index] != (byte)'\r')
            {
                normalized.WriteByte(content[index]);
                continue;
            }

            if (index + 1 < content.Length && content[index + 1] == (byte)'\n')
            {
                index++;
            }

            normalized.WriteByte((byte)'\n');
        }

        return normalized.ToArray();
    }

    private static void ValidateHistoricalAdditionSemantics()
    {
        var normalized = Encoding.UTF8.GetBytes("same\n");
        var entry = new ImmutableHistoricalDocumentRecord(
            "docs/review/synthetic.md",
            normalized.Length,
            Sha256(normalized));

        Action identicalReAdditions = () => ValidateHistoricalAdditions(
            entry,
            [
                ("first-addition", Encoding.UTF8.GetBytes("same\r\n")),
                ("second-addition", Encoding.UTF8.GetBytes("same\n"))
            ]);
        identicalReAdditions.Should().NotThrow(
            "re-adding byte-identical normalized history must remain valid");

        Action divergentReAddition = () => ValidateHistoricalAdditions(
            entry,
            [
                ("first-addition", Encoding.UTF8.GetBytes("same\n")),
                ("divergent-addition", Encoding.UTF8.GetBytes("different\n"))
            ]);
        divergentReAddition.Should().Throw<InvalidDataException>()
            .WithMessage("*divergent-addition*");
    }

    private static void ValidateHistoricalAdditions(
        ImmutableHistoricalDocumentRecord entry,
        IEnumerable<(string Commit, byte[] Content)> additions)
    {
        foreach (var (commit, content) in additions)
        {
            var normalized = NormalizeHistoricalDocumentBytes(content);
            if (normalized.Length != entry.Bytes ||
                !string.Equals(Sha256(normalized), entry.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException(
                    $"Historical record '{entry.Path}' does not reproduce its catalogued normalized bytes " +
                    $"at Git addition {commit}.");
            }
        }
    }

    private static void ValidateAppendOnlyHistoricalRecords(
        string root,
        ImmutableDocumentHistoryFixture fixture)
    {
        var appendOnlyPaths = fixture.AppendOnlyRecords
            .Select(entry => entry.Path)
            .ToHashSet(StringComparer.Ordinal);
        var additionHistory = RunGit(
            root,
            "log",
            "--full-history",
            "-m", // Include records first introduced by a merge checkpoint.
            "--diff-filter=A",
            "--name-only",
            "--format=",
            $"{fixture.BaselineCommit}..HEAD",
            "--",
            ImmutableDocumentationPrefixes[0].TrimEnd('/'),
            ImmutableDocumentationPrefixes[1].TrimEnd('/'));
        additionHistory.ExitCode.Should().Be(0, additionHistory.StandardError);
        var committedPostBaselinePaths = NormalizeLineEndings(additionHistory.StandardOutput)
            .Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToArray();
        committedPostBaselinePaths.Should().OnlyContain(
            path => appendOnlyPaths.Contains(path),
            "every historical record first added after the fixed baseline must remain cataloged");
        committedPostBaselinePaths.Should().OnlyContain(
            path => File.Exists(Path.Combine(root, path.Replace('/', Path.DirectorySeparatorChar))),
            "a committed historical record cannot be deleted or moved without an explicit reviewed tombstone mechanism");

        HashSet<string>? activeFreezePaths = null;

        foreach (var entry in fixture.AppendOnlyRecords)
        {
            var path = Path.Combine(root, entry.Path.Replace('/', Path.DirectorySeparatorChar));
            File.Exists(path).Should().BeTrue($"append-only post-baseline record {entry.Path} must exist");
            var worktreeBytes = NormalizeHistoricalDocumentBytes(File.ReadAllBytes(path));
            worktreeBytes.Should().HaveCount(entry.Bytes);
            Sha256(worktreeBytes).Should().Be(entry.Sha256.ToLowerInvariant());

            var history = RunGit(
                root,
                "log",
                "--full-history",
                "-m",
                "--diff-filter=A",
                "--format=%H",
                "--reverse",
                "HEAD",
                "--",
                entry.Path);
            history.ExitCode.Should().Be(0, history.StandardError);
            var introductionCommits = NormalizeLineEndings(history.StandardOutput)
                .Split('\n', StringSplitOptions.RemoveEmptyEntries)
                .Distinct(StringComparer.Ordinal)
                .ToArray();
            if (introductionCommits.Length == 0)
            {
                activeFreezePaths ??= ReadNormalizedReviewManifestPaths(
                    root,
                    fixture.ActiveFreezeManifestPath);
                activeFreezePaths.Should().Contain(
                    entry.Path,
                    "an uncommitted post-baseline record must be byte-pinned by the active reviewed freeze");
                continue;
            }

            ValidateHistoricalAdditions(
                entry,
                introductionCommits.Select(commit => (
                    commit,
                    ReadGitBlob(root, commit, entry.Path))));
        }
    }

    private static string BuildPublishedSemanticAppendix(string sourceArtifact)
    {
        const string temporaryLeasePublicationNote =
            "\nThe lease requirement remains in the active change delta until Section 6 performs its canonical\n" +
            "promotion. This citation records the approved normative target; it does not claim current product\n" +
            "conformance or authorize Section 6 implementation.\n";
        const string sourceAdmissionExclusion =
            "- A third live-fiber admission quantity exists in the current implementation. Task 5.13 removed it;\n" +
            "  the v1 execution model has only host execution-path capacity and node-local `ForEach` admission.";
        const string publishedAdmissionExclusion =
            "- `MaxActiveFibers` or another third live-fiber admission quantity exists in the current implementation.\n" +
            "  Task 5.13 removed that quantity; the v1 execution model has only host execution-path capacity and\n" +
            "  node-local `ForEach` admission.";

        return sourceArtifact
            .Replace("(../specs/", "(../../openspec/specs/", StringComparison.Ordinal)
            .Replace("(../../../specs/", "(../../openspec/specs/", StringComparison.Ordinal)
            .Replace("[reshape durable-runtime delta:", "[durable-runtime:", StringComparison.Ordinal)
            .Replace(temporaryLeasePublicationNote, string.Empty, StringComparison.Ordinal)
            .Replace(sourceAdmissionExclusion, publishedAdmissionExclusion, StringComparison.Ordinal);
    }

    private static string[] EnumerateTask71ActiveCorpusSourcePaths(string root)
    {
        var paths = new List<string>(ActiveCorpusRootDocumentPaths);
        paths.AddRange(Directory
            .EnumerateFiles(Path.Combine(root, DocumentationRoot), "*", SearchOption.AllDirectories)
            .Where(path => ActiveDocumentationExtensions.Contains(
                Path.GetExtension(path),
                StringComparer.OrdinalIgnoreCase))
            .Select(path => RelativePath(root, path))
            .Where(path => !IsImmutableDocumentationPath(path)));
        paths.AddRange(Directory
            .EnumerateFiles(
                Path.Combine(root, CanonicalOpenSpecSpecsRoot.Replace('/', Path.DirectorySeparatorChar)),
                OpenSpecSpecFileName,
                SearchOption.AllDirectories)
            .Select(path => RelativePath(root, path)));

        var changesRoot = Path.Combine(root, OpenSpecChangesRoot.Replace('/', Path.DirectorySeparatorChar));
        foreach (var changeDirectory in Directory
                     .EnumerateDirectories(changesRoot)
                     .Where(path => !string.Equals(
                         Path.GetFileName(path),
                         ArchivedChangesDirectoryName,
                         StringComparison.Ordinal)))
        {
            paths.AddRange(ActiveChangePlanningFileNames
                .Select(fileName => Path.Combine(changeDirectory, fileName))
                .Where(File.Exists)
                .Select(path => RelativePath(root, path)));
            var specsDirectory = Path.Combine(changeDirectory, ActiveChangeSpecsDirectoryName);
            if (Directory.Exists(specsDirectory))
            {
                paths.AddRange(Directory
                    .EnumerateFiles(specsDirectory, OpenSpecSpecFileName, SearchOption.AllDirectories)
                    .Select(path => RelativePath(root, path)));
            }
        }

        return paths
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToArray();
    }

    private static int GetLineNumber(string content, int characterIndex)
    {
        var lineNumber = 1;
        for (var index = 0; index < characterIndex; index++)
        {
            if (content[index] == '\n')
            {
                lineNumber++;
            }
        }

        return lineNumber;
    }

    private static bool IsImmutableDocumentationPath(string path) =>
        ImmutableDocumentationPrefixes.Any(prefix => path.StartsWith(prefix, StringComparison.Ordinal));

    private static string ReadExactMarkdownSection(string document, string heading)
    {
        var matches = Regex.Matches(
            document,
            $"(?m)^{Regex.Escape(heading)}$",
            RegexOptions.CultureInvariant);
        if (matches.Count != 1)
        {
            throw new InvalidDataException(
                $"Markdown heading '{heading}' must appear exactly once, found {matches.Count}.");
        }

        var start = matches[0].Index;
        var end = document.IndexOf("\n## ", start + heading.Length, StringComparison.Ordinal);
        return document[start..(end < 0 ? document.Length : end)];
    }

    private static string ReadNumberedRequirementBlock(string document, string identity)
    {
        var heading = $"### {identity}";
        var start = document.IndexOf(heading, StringComparison.Ordinal);
        if (start < 0)
        {
            throw new InvalidDataException($"Numbered requirement {identity} was not found.");
        }

        var end = document.IndexOf("\n##", start + heading.Length, StringComparison.Ordinal);
        return document[start..(end < 0 ? document.Length : end)];
    }

    private static string ReadAcceptanceCriterionBlock(string catalog, string criterionId)
    {
        var pattern = $@"(?ms)^- \*\*{Regex.Escape(criterionId)}\*\*.*?(?=^- \*\*AC-|^## |\z)";
        var matches = Regex.Matches(catalog, pattern, RegexOptions.CultureInvariant);
        if (matches.Count != 1)
        {
            throw new InvalidDataException(
                $"Acceptance criterion {criterionId} must appear exactly once, found {matches.Count}.");
        }

        return matches[0].Value.TrimEnd();
    }

    private static DeltaRequirement[] ReadTask53ActiveDeltaRequirements(string root)
    {
        var changesRoot = Path.Combine(root, "openspec", "changes");
        var requirements = new List<DeltaRequirement>();
        foreach (var changeRoot in Directory
                     .EnumerateDirectories(changesRoot)
                     .Where(path => !string.Equals(
                         GetDirectoryName(path),
                         "archive",
                         StringComparison.Ordinal))
                     .Order(StringComparer.Ordinal))
        {
            var change = GetDirectoryName(changeRoot);
            var declaredCapabilities = ReadDeclaredCapabilities(
                root,
                Path.Combine(changeRoot, "proposal.md"));
            foreach (var capabilityDirectory in ReadCapabilityDirectories(
                         Path.Combine(changeRoot, "specs")))
            {
                var capability = GetDirectoryName(capabilityDirectory);
                var capabilityKind = declaredCapabilities
                    .Single(declared => string.Equals(
                        declared.Name,
                        capability,
                        StringComparison.Ordinal))
                    .Kind;
                requirements.AddRange(ReadDeltaRequirements(
                    root,
                    change,
                    capability,
                    capabilityKind,
                    Path.Combine(capabilityDirectory, "spec.md")));
            }
        }

        return requirements.ToArray();
    }

    private static string RequirementBody(string block)
    {
        var headingTerminator = block.IndexOf('\n');
        return headingTerminator < 0 ? string.Empty : block[(headingTerminator + 1)..];
    }

    private static void PreserveRuntimeConcurrencyStrayDisposition(string root, string changesRoot)
    {
        const string changeName = "add-runtime-concurrency-limits";
        var activeRoot = Path.Combine(changesRoot, changeName);
        var archiveRoot = Path.Combine(changesRoot, "archive");
        var archivedRoots = Directory.Exists(archiveRoot)
            ? Directory
                .EnumerateDirectories(archiveRoot)
                .Where(path => GetDirectoryName(path).EndsWith(
                    $"-{changeName}",
                    StringComparison.Ordinal))
                .ToArray()
            : [];
        var recordedRoots = archivedRoots
            .Concat(Directory.Exists(activeRoot) ? [activeRoot] : [])
            .Order(StringComparer.Ordinal)
            .ToArray();
        if (recordedRoots.Length != 1)
        {
            throw new InvalidDataException(
                $"Expected exactly one active or archived record for '{changeName}', found " +
                $"{recordedRoots.Length}: {string.Join(", ", recordedRoots.Select(path => RelativePath(root, path)))}.");
        }

        var runtimeConcurrencyRoot = recordedRoots[0];
        var runtimeConcurrencyCapabilities = ReadCapabilityDirectories(
                Path.Combine(runtimeConcurrencyRoot, "specs"))
            .Select(GetDirectoryName)
            .ToArray();
        var declaredRuntimeConcurrencyCapabilities = ReadDeclaredCapabilities(
                root,
                Path.Combine(runtimeConcurrencyRoot, "proposal.md"))
            .Select(capability => capability.Name)
            .Order(StringComparer.Ordinal)
            .ToArray();

        runtimeConcurrencyCapabilities.Should().Equal("runtime-resource-governance");
        declaredRuntimeConcurrencyCapabilities.Should().Equal(runtimeConcurrencyCapabilities);
        Directory.Exists(Path.Combine(
                runtimeConcurrencyRoot,
                "specs",
                "state-driven-runtime"))
            .Should().BeFalse(
                "the former state-driven-runtime directory was a verified stray, not a declared delta");
    }

    private static string[] ReadCapabilityDirectories(string specsRoot) =>
        Directory.Exists(specsRoot)
            ? Directory.EnumerateDirectories(specsRoot).Order(StringComparer.Ordinal).ToArray()
            : [];

    private static void RequireSpecFiles(
        string root,
        IEnumerable<string> capabilityDirectories,
        string corpus)
    {
        var missingSpecs = capabilityDirectories
            .Where(path => !File.Exists(Path.Combine(path, "spec.md")))
            .Select(path => RelativePath(root, path))
            .Order(StringComparer.Ordinal)
            .ToArray();
        if (missingSpecs.Length > 0)
        {
            throw new InvalidDataException(
                $"Every {corpus} capability directory must contain spec.md; missing: " +
                string.Join(", ", missingSpecs));
        }
    }

    private static DeclaredCapability[] ReadDeclaredCapabilities(string root, string proposalPath)
    {
        if (!File.Exists(proposalPath))
        {
            throw new InvalidDataException(
                $"OpenSpec change record '{RelativePath(root, proposalPath)}' must contain proposal.md.");
        }

        var lines = File.ReadAllLines(proposalPath);
        var capabilitiesStart = Array.FindIndex(
            lines,
            line => string.Equals(line, "## Capabilities", StringComparison.Ordinal));
        if (capabilitiesStart < 0)
        {
            throw new InvalidDataException(
                $"Proposal '{RelativePath(root, proposalPath)}' must contain an exact '## Capabilities' heading.");
        }

        var impactStart = Array.FindIndex(
            lines,
            capabilitiesStart + 1,
            line => string.Equals(line, "## Impact", StringComparison.Ordinal));
        if (impactStart < 0)
        {
            throw new InvalidDataException(
                $"Proposal '{RelativePath(root, proposalPath)}' must contain '## Impact' after '## Capabilities'.");
        }

        var declaredCapabilities = new List<DeclaredCapability>();
        CapabilityKind? currentKind = null;
        for (var index = capabilitiesStart + 1; index < impactStart; index++)
        {
            currentKind = lines[index] switch
            {
                "### New Capabilities" => CapabilityKind.New,
                "### Modified Capabilities" => CapabilityKind.Modified,
                _ => currentKind
            };

            var match = Regex.Match(lines[index], @"^- `(?<name>[^`]+)`: ");
            if (!match.Success)
            {
                continue;
            }

            if (currentKind is null)
            {
                throw new InvalidDataException(
                    $"Capability '{match.Groups["name"].Value}' in '{RelativePath(root, proposalPath)}' " +
                    "must follow '### New Capabilities' or '### Modified Capabilities'.");
            }

            declaredCapabilities.Add(new DeclaredCapability(
                match.Groups["name"].Value,
                currentKind.Value));
        }

        var duplicates = declaredCapabilities
            .GroupBy(capability => capability.Name, StringComparer.Ordinal)
            .Where(group => group.Count() > 1)
            .Select(group => group.Key)
            .Order(StringComparer.Ordinal)
            .ToArray();
        if (duplicates.Length > 0)
        {
            throw new InvalidDataException(
                $"Proposal '{RelativePath(root, proposalPath)}' declares duplicate capabilities: " +
                string.Join(", ", duplicates));
        }

        return declaredCapabilities
            .OrderBy(capability => capability.Name, StringComparer.Ordinal)
            .ToArray();
    }

    private static void ReconcileDeclaredCapabilities(
        string root,
        string changeRoot,
        IReadOnlyCollection<DeclaredCapability> declaredCapabilities,
        IEnumerable<string> capabilityDirectories)
    {
        var declaredNames = declaredCapabilities
            .Select(capability => capability.Name)
            .ToHashSet(StringComparer.Ordinal);
        var actualNames = capabilityDirectories
            .Select(GetDirectoryName)
            .ToHashSet(StringComparer.Ordinal);
        var undeclaredDirectories = actualNames
            .Except(declaredNames, StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToArray();
        var missingDirectories = declaredNames
            .Except(actualNames, StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToArray();
        if (undeclaredDirectories.Length == 0 && missingDirectories.Length == 0)
        {
            return;
        }

        throw new InvalidDataException(
            $"Change '{RelativePath(root, changeRoot)}' proposal/capability-directory mismatch. " +
            $"Undeclared directories: [{string.Join(", ", undeclaredDirectories)}]. " +
            $"Declared capabilities without directories: [{string.Join(", ", missingDirectories)}].");
    }

    private static IReadOnlyDictionary<string, CanonicalRequirement> ReadCanonicalRequirements(
        string root,
        string specPath,
        bool beforeR07 = false)
    {
        var requirements = beforeR07
            ? ReadRequirementBlocks(BeforeR07LegacyResizeCanonical(root, RelativePath(root, specPath),
                NormalizeLineEndings(OpenSpec24History.ReadAllText(specPath))).Split('\n'), RelativePath(root, specPath), false)
            : ReadRequirementBlocks(root, specPath, isDelta: false);
        if (beforeR07)
        {
            var path = RelativePath(root, specPath);
            var currentHeadings = DagObserverOwners.Where(owner => path == $"openspec/specs/{owner.Capability}/spec.md")
                .Select(owner => owner.Heading).ToHashSet(StringComparer.Ordinal);
            if (path == DurableStateQueryCanonical)
                currentHeadings.Add(DurableStateQueryRequirement);
            if (path == AddressedWakeCanonical)
                currentHeadings.Add("DAG cancellation separates new appends from replay");
            if (currentHeadings.Count != 0)
                requirements = requirements.Where(block => !currentHeadings.Contains(block.Requirement))
                    .Concat(ReadRequirementBlocks(root, specPath, isDelta: false)
                        .Where(block => currentHeadings.Contains(block.Requirement))).ToArray();
        }
        var duplicates = requirements
            .GroupBy(requirement => requirement.Requirement, StringComparer.Ordinal)
            .Where(group => group.Count() > 1)
            .Select(group => group.Key)
            .Order(StringComparer.Ordinal)
            .ToArray();
        if (duplicates.Length > 0)
        {
            throw new InvalidDataException(
                $"Canonical spec '{RelativePath(root, specPath)}' contains duplicate requirement headings: " +
                string.Join(", ", duplicates));
        }

        return requirements.ToDictionary(
            requirement => requirement.Requirement,
            requirement => new CanonicalRequirement(requirement.Requirement, requirement.Block),
            StringComparer.Ordinal);
    }

    private static string ReadCanonicalPreamble(string root, string specPath)
    {
        const string requirementPrefix = "### Requirement: ";
        var text = NormalizeLineEndings(OpenSpec24History.ReadAllText(specPath));
        var requirementIndex = text.IndexOf(requirementPrefix, StringComparison.Ordinal);
        if (requirementIndex < 0 ||
            (requirementIndex > 0 && text[requirementIndex - 1] != '\n'))
        {
            throw new InvalidDataException(
                $"Canonical spec '{RelativePath(root, specPath)}' must contain a line-start requirement heading.");
        }

        return text[..requirementIndex];
    }

    private static DeltaRequirement[] ReadDeltaRequirements(
        string root,
        string change,
        string capability,
        CapabilityKind capabilityKind,
        string specPath)
    {
        var requirements = ReadRequirementBlocks(root, specPath, isDelta: true)
            .Select(requirement => new DeltaRequirement(
                change,
                capability,
                capabilityKind,
                requirement.Requirement,
                requirement.Operation ?? throw new InvalidDataException(
                    $"Delta requirement '{requirement.Requirement}' in '{RelativePath(root, specPath)}' " +
                    "has no operation."),
                requirement.Block))
            .ToArray();
        foreach (var removed in requirements.Where(requirement =>
                     requirement.Operation == RequirementOperation.Removed))
        {
            var blockLines = removed.Block.Split('\n');
            if (!blockLines.Any(line =>
                    line.StartsWith("**Reason**:", StringComparison.Ordinal) &&
                    line.Length > "**Reason**:".Length) ||
                !blockLines.Any(line =>
                    line.StartsWith("**Migration**:", StringComparison.Ordinal) &&
                    line.Length > "**Migration**:".Length))
            {
                throw new InvalidDataException(
                    $"Removed requirement '{removed.Capability} :: {removed.Requirement}' in " +
                    $"'{RelativePath(root, specPath)}' must contain non-empty **Reason** and **Migration** lines.");
            }
        }

        if (requirements.Length == 0)
        {
            throw new InvalidDataException(
                $"Active delta '{RelativePath(root, specPath)}' must contain at least one requirement heading.");
        }

        return requirements;
    }

    private static RequirementBlock[] ReadRequirementBlocks(
        string root,
        string specPath,
        bool isDelta)
    {
        return ReadRequirementBlocks(
            OpenSpec24History.ReadAllText(specPath).ReplaceLineEndings("\n").Split('\n'),
            RelativePath(root, specPath),
            isDelta);
    }

    private static RequirementBlock[] ReadRequirementBlocks(
        string[] lines,
        string source,
        bool isDelta)
    {
        var requirements = new List<RequirementBlock>();
        RequirementOperation? operation = null;
        for (var index = 0; index < lines.Length; index++)
        {
            if (isDelta && lines[index].StartsWith("## ", StringComparison.Ordinal))
            {
                operation = lines[index] switch
                {
                    "## ADDED Requirements" => RequirementOperation.Added,
                    "## MODIFIED Requirements" => RequirementOperation.Modified,
                    "## REMOVED Requirements" => RequirementOperation.Removed,
                    _ => null
                };
            }

            const string requirementPrefix = "### Requirement: ";
            if (!lines[index].StartsWith(requirementPrefix, StringComparison.Ordinal))
            {
                continue;
            }

            if (isDelta && operation is null)
            {
                throw new InvalidDataException(
                    $"Requirement heading in '{source}' must follow an " +
                    "ADDED, MODIFIED, or REMOVED Requirements section.");
            }

            var end = index + 1;
            while (end < lines.Length &&
                   !lines[end].StartsWith(requirementPrefix, StringComparison.Ordinal) &&
                   !lines[end].StartsWith("## ", StringComparison.Ordinal))
            {
                end++;
            }

            var lastContentLine = end - 1;
            while (lastContentLine > index && lines[lastContentLine].Length == 0)
            {
                lastContentLine--;
            }

            requirements.Add(new RequirementBlock(
                lines[index][requirementPrefix.Length..],
                operation,
                string.Join('\n', lines[index..(lastContentLine + 1)])));
            index = end - 1;
        }

        return requirements.ToArray();
    }

    private const string StorageChange = "isolate-workflow-storage-contention";
    private const string StorageCapability = "durable-persistence-and-outbox";
    private const string StorageHeading = "First-release provider ownership and schemas are exact";

    private static string ValidateStorageSuccessor(string root, IReadOnlyCollection<DeltaRequirement> active)
    {
        ValidateResolvedPostGateOwnerChain(root, active, StorageCapability, StorageHeading,
            ["reshape-developer-facing-interfaces", DagRunChange, SqlSupportChange, StorageChange]);
        var successor = active.Single(item => item.Change == StorageChange &&
            item.Operation == RequirementOperation.Modified);
        successor.Capability.Should().Be(StorageCapability);
        successor.Requirement.Should().Be(StorageHeading);
        Sha256(successor.Block).Should().Be("94950359e0f89085f96947fc482e7cb3d12f270079f01231883bde0483154e10");
        var predecessor = ReadResolvedPostGateOwner(root, SqlSupportChange, StorageCapability, StorageHeading);
        // Both pre-2.4 provenance and the current wording of the SQL support predecessor are binding.
        Sha256(predecessor.Block).Should().Be("6b20fa2d5ceb7f73f3f199e737c44eb437951943578dc4894141f1e95fe69368");
        var path = $"openspec/changes/{SqlSupportChange}/specs/{StorageCapability}/spec.md";
        var live = NormalizeLineEndings(File.ReadAllText(Path.Combine(root, path)));
        var prior = ReadRequirementBlocks(live.Split('\n'), path, true).Single(item => item.Requirement == StorageHeading);
        Sha256(prior.Block).Should().Be("be3a3e7fa4fb425daede75a9903d9ca4feff0ad8d0dfa50cb9e2af3c01dc1523");
        return successor.Block;
    }

    private static ProvenanceRow AfterStorageAmendment(ProvenanceRow prior, string storageBlock)
    {
        // Validate the complete historical chain first. Only these three original
        // owners now point to the reviewed storage block in the live inventory.
        var requirement = prior.Requirement;
        if (requirement.Capability != StorageCapability || requirement.Requirement != StorageHeading ||
            requirement.Change == StorageChange) return prior;

        requirement.Change.Should().BeOneOf("reshape-developer-facing-interfaces", DagRunChange, SqlSupportChange);
        prior.State.Should().Be(requirement.Change == SqlSupportChange
            ? ProvenanceState.Synchronized
            : ProvenanceState.SupersededByApprovedSuccessor);
        return CreateProvenanceRow(requirement, ProvenanceState.SupersededByApprovedSuccessor, storageBlock);
    }

    private static ProvenanceRow ClassifyLiveAmendment(string root, DeltaRequirement requirement)
    {
        var relative = $"openspec/specs/{requirement.Capability}/spec.md";
        var live = NormalizeLineEndings(File.ReadAllText(Path.Combine(root, relative)));
        _ = OpenSpec24History.BeforeOwnership(relative, live);
        var blocks = ReadRequirementBlocks(live.Split('\n'), relative, false);
        var current = blocks.Single(item => item.Requirement == requirement.Requirement);
        current.Block.Should().Be(requirement.Block, "the reviewed delta must match the live requirement");
        return CreateProvenanceRow(requirement, ProvenanceState.Synchronized, current.Block);
    }

    private static void ValidateChangeToCanonicalProvenance(
        string root,
        IEnumerable<string> canonicalCapabilityDirectories,
        IReadOnlyDictionary<string, IReadOnlyDictionary<string, CanonicalRequirement>> canonicalRequirements,
        IEnumerable<DeltaRequirement> activeDeltaRequirements,
        IEnumerable<string> activeCapabilityDirectories,
        string storageBlock)
    {
        const string recordFormat =
            "change\\tcapability\\tcapability-kind\\toperation\\trequirement\\tstate\\t" +
            "delta-block-sha256\\tcanonical-block-sha256-or-dash";
        var checkpoint = FixtureDefinitions.Read<OpenSpecProvenanceCheckpoint>(
            "tests/OrcaCore.DeveloperSurface.Guards/Fixtures/openspec-provenance-checkpoint.json");
        var postGateCheckpoint = FixtureDefinitions.Read<PostGateAmendmentCheckpoint>(
            "tests/OrcaCore.DeveloperSurface.Guards/Fixtures/post-gate-amendment-path.json");
        var beforeDagObserver = PriorDagObserverCanonical(root, canonicalRequirements);
        var support = ReadSqlSupportContract(root);
        var beforeSupport = PriorAmendmentCanonical(root, beforeDagObserver, support, SqlSupportSynchronized);
        var recovery = ReadRecoveryContract(root);
        var beforeRecovery = PriorAmendmentCanonical(root, beforeSupport, recovery, RecoverySynchronized);
        var observation = ReadObservationContract(root);
        var beforeObservation = PriorAmendmentCanonical(root, beforeRecovery, observation, ObservationSynchronized);
        var fidelity = ReadFidelityContract(root);
        var previous = PriorValueFidelityCanonical(root, beforeObservation, fidelity);
        var rows = activeDeltaRequirements
            .Select(requirement => requirement.Change is "add-shared-execution-resource-limits" or "serialize-workflow-instance-execution" or "define-protected-execution-lifecycle" or
                                   "unify-durable-continuation-scheduling" or "rebuild-dag-run-projections" or
                                   "bound-durable-continuation-grouping" or "configure-durable-host-policies" or StorageChange or
                                   "optimize-postgresql-workflow-storage" or "optimize-sqlserver-workflow-storage" or
                                   "observe-durable-workflow-state" or "serialize-lease-confirmation-outcomes" or
                                   "validate-outbox-settlement-targets" or
                                   "centralize-internal-lifecycle-transitions" or
                                   "admit-waiting-workflow-failure" ||
                                   IsTypedEventChange(requirement.Change)
                ? ClassifyLiveAmendment(root, requirement)
                : requirement.Change is DagObserverChange or DurableStateQueryChange
                ? ClassifyProvenance(canonicalRequirements, requirement)
                : AfterAmendment(canonicalRequirements, beforeDagObserver, requirement,
                    requirement.Change == SqlSupportChange
                        ? ClassifyProvenance(beforeDagObserver, requirement)
                        : AfterAmendment(beforeDagObserver, beforeSupport, requirement,
                            ClassifyRecoveryProvenance(root, beforeSupport, beforeRecovery, beforeObservation, previous,
                                requirement, postGateCheckpoint))))
            .Select(row => AfterStorageAmendment(row, storageBlock))
            .OrderBy(row => row.RecordLine, StringComparer.Ordinal)
            .ToArray();
        var record = string.Join('\n', rows.Select(row => row.RecordLine)) + "\n";
        var recordBytes = Encoding.UTF8.GetBytes(record);

        CaptureProvenanceCandidate(root, record);
        checkpoint.SchemaVersion.Should().Be(6);
        checkpoint.RecordFormat.Should().Be(recordFormat);
        rows.Should().HaveCount(checkpoint.RecordCount);
        recordBytes.Should().HaveCount(checkpoint.RecordBytes);
        var recordSha256 = Sha256(record);
        recordSha256.Should().Be(
            checkpoint.RecordSha256,
            "the recomputed provenance record SHA-256 is {0}",
            recordSha256);

        var pending = rows
            .Where(row => row.State is
                ProvenanceState.PendingAddition or
                ProvenanceState.PendingAddedCanonicalConflict or
                ProvenanceState.PendingModification or
                ProvenanceState.PendingRemoval)
            .ToArray();
        var actualPending = pending
            .GroupBy(row => row.Requirement.Capability, StringComparer.Ordinal)
            .OrderBy(group => group.Key, StringComparer.Ordinal)
            .Select(group => new ProvenanceCapabilityCount(group.Key, group.Count()))
            .ToArray();
        actualPending.Should().Equal(
            checkpoint.PendingCanonicalOperations
                .OrderBy(item => item.Capability, StringComparer.Ordinal)
                .Select(item => new ProvenanceCapabilityCount(item.Capability, item.Count)));

        ValidatePostGateAmendmentPath(root, previous, postGateCheckpoint);
        foreach (var operation in checkpoint.PendingCanonicalOperations)
        {
            var taskLedger = File.ReadAllText(Path.Combine(
                ResolveChangeRecord(root, operation.TurnsGreenChange),
                "tasks.md"));
            var taskBlock = ReadOpenTaskBlock(taskLedger, operation.TurnsGreenTask);
            taskBlock.Should().Contain(
                $"`{operation.Capability}` ({operation.Count})",
                "the turns-green task must explicitly own the capability and exact pending count");
        }

        var actualNewCapabilities = rows
            .Where(row => row.State == ProvenanceState.NewCapabilityOutsideCanonical)
            .GroupBy(row => row.Requirement.Capability, StringComparer.Ordinal)
            .OrderBy(group => group.Key, StringComparer.Ordinal)
            .Select(group => new ProvenanceCapabilityCount(group.Key, group.Count()))
            .ToArray();
        actualNewCapabilities.Should().Equal(
            checkpoint.ActiveNewCapabilitiesOutsideCanonical
                .OrderBy(item => item.Capability, StringComparer.Ordinal)
                .Select(item => new ProvenanceCapabilityCount(item.Capability, item.Count)));
        foreach (var disposition in checkpoint.ActiveNewCapabilitiesOutsideCanonical)
        {
            disposition.Disposition.Should().NotBeNullOrWhiteSpace();
            File.Exists(Path.Combine(root, disposition.Evidence.Replace('/', Path.DirectorySeparatorChar)))
                .Should().BeTrue(
                    "every active new capability outside canonical must cite repository evidence");
        }

        var actualNewCapabilitiesAlreadyCanonical = rows
            .Where(row =>
                row.Requirement.CapabilityKind == CapabilityKind.New &&
                canonicalRequirements.ContainsKey(row.Requirement.Capability))
            .GroupBy(
                row => $"{row.Requirement.Change}\0{row.Requirement.Capability}",
                StringComparer.Ordinal)
            .OrderBy(group => group.Key, StringComparer.Ordinal)
            .Select(group => new ProvenanceDeclaredNewCapability(
                group.First().Requirement.Change,
                group.First().Requirement.Capability,
                group.Count()))
            .ToArray();
        actualNewCapabilitiesAlreadyCanonical.Should().Equal(
            checkpoint.ActiveNewCapabilitiesAlreadyCanonical
                .OrderBy(item => $"{item.Change}\0{item.Capability}", StringComparer.Ordinal)
                .Select(item => new ProvenanceDeclaredNewCapability(
                    item.Change,
                    item.Capability,
                    item.Count)));
        foreach (var disposition in checkpoint.ActiveNewCapabilitiesAlreadyCanonical)
        {
            disposition.Disposition.Should().NotBeNullOrWhiteSpace();
            File.Exists(Path.Combine(root, disposition.Evidence.Replace('/', Path.DirectorySeparatorChar)))
                .Should().BeTrue(
                    "every declared-new capability already in canonical must cite repository evidence");
            if (disposition.PostGateAmendmentId == MetadataChange)
            {
                disposition.Change.Should().Be(MetadataChange);
                disposition.Capability.Should().Be("durable-resume-metadata");
                disposition.Count.Should().Be(4);
                ValidateDurableMetadataAmendment(root);
                continue;
            }
            if (disposition.PostGateAmendmentId == ContinuationChange)
            {
                disposition.Change.Should().Be(ContinuationChange);
                disposition.Capability.Should().Be("ephemeral-continuation-ownership");
                disposition.Count.Should().Be(4);
                ValidateContinuationAmendment(root);
                continue;
            }
            var amendment = postGateCheckpoint.Amendments.SingleOrDefault(item =>
                string.Equals(item.Id, disposition.PostGateAmendmentId, StringComparison.Ordinal));
            amendment.Should().NotBeNull(
                "every declared-new/already-canonical capability must link one permanent post-gate record");
            amendment!.OwningChange.Should().Be(disposition.Change);
            amendment.Capability.Should().Be(disposition.Capability);
            amendment.DeclaredRequirementCount.Should().Be(disposition.Count);
        }

        ValidateCanonicalCapabilityInventory(
            root,
            canonicalCapabilityDirectories,
            checkpoint);
        ValidateCapabilityDirectoryInventory(
            root,
            activeCapabilityDirectories,
            checkpoint);
        ValidateHistoricalCanonicalRemovals(root, rows, checkpoint);
        ValidateInfrastructureGuardCiLane(root);
        ValidateReviewArtifact(root, rows, checkpoint);

        checkpoint.SemanticApprovalEligible.Should().Be(pending.Length == 0);
        var semanticApproval = () => RequireSemanticApproval(pending);
        if (checkpoint.SemanticApprovalEligible)
        {
            semanticApproval.Should().NotThrow(
                "the checkpoint fixture declares complete change-to-canonical provenance");
        }
        else
        {
            semanticApproval.Should().Throw<InvalidDataException>()
                .WithMessage($"*{pending.Length} unresolved change-to-canonical operation(s)*")
                .WithMessage("*Structural OpenSpec validation is not semantic approval.*");
        }
    }

    private static void ValidateCapabilityDirectoryInventory(
        string root,
        IEnumerable<string> activeCapabilityDirectories,
        OpenSpecProvenanceCheckpoint checkpoint)
    {
        const string recordFormat =
            "repository-relative active openspec/changes/*/specs/*/ path with forward slashes and one trailing slash";
        var paths = activeCapabilityDirectories
            .Select(path => $"{RelativePath(root, path).TrimEnd('/')}/")
            .Order(StringComparer.Ordinal)
            .ToArray();
        var record = string.Join('\n', paths) + "\n";
        var bytes = Encoding.UTF8.GetBytes(record);

        checkpoint.CapabilityDirectoryRecordFormat.Should().Be(recordFormat);
        paths.Should().HaveCount(checkpoint.CapabilityDirectoryCount);
        bytes.Should().HaveCount(checkpoint.CapabilityDirectoryBytes);
        Sha256(record).Should().Be(checkpoint.CapabilityDirectorySha256);
    }

    private static void ValidateCanonicalCapabilityInventory(
        string root,
        IEnumerable<string> canonicalCapabilityDirectories,
        OpenSpecProvenanceCheckpoint checkpoint)
    {
        const string recordFormat =
            "repository-relative openspec/specs/*/ path with forward slashes and one trailing slash";
        var paths = canonicalCapabilityDirectories
            .Select(path => $"{RelativePath(root, path).TrimEnd('/')}/")
            .Order(StringComparer.Ordinal)
            .ToArray();
        var record = string.Join('\n', paths) + "\n";
        var bytes = Encoding.UTF8.GetBytes(record);

        checkpoint.CanonicalCapabilityRecordFormat.Should().Be(recordFormat);
        paths.Should().HaveCount(checkpoint.CanonicalCapabilityCount);
        bytes.Should().HaveCount(checkpoint.CanonicalCapabilityBytes);
        Sha256(record).Should().Be(checkpoint.CanonicalCapabilitySha256);

        const string preambleRecordFormat =
            "capability\\tnormalized canonical preamble SHA-256, sorted by capability with LF and one final LF";
        var preambles = canonicalCapabilityDirectories
            .Select(path => new CanonicalPreambleHash(
                GetDirectoryName(path),
                Sha256(ReadCanonicalPreamble(root, Path.Combine(path, "spec.md")))))
            .OrderBy(item => item.Capability, StringComparer.Ordinal)
            .ToArray();
        var preambleRecord = string.Join(
            '\n',
            preambles.Select(item => $"{item.Capability}\t{item.NormalizedSha256}")) + "\n";
        var preambleBytes = Encoding.UTF8.GetBytes(preambleRecord);

        checkpoint.CanonicalPreambleRecordFormat.Should().Be(preambleRecordFormat);
        preambles.Should().Equal(
            checkpoint.CanonicalPreambles.OrderBy(item => item.Capability, StringComparer.Ordinal),
            "every canonical preamble, including ## Purpose, must remain byte-stable after LF normalization");
        preambles.Should().HaveCount(checkpoint.CanonicalPreambleCount);
        preambleBytes.Should().HaveCount(checkpoint.CanonicalPreambleBytes);
        Sha256(preambleRecord).Should().Be(checkpoint.CanonicalPreambleSha256);
    }

    private static void ValidatePostGateAmendmentPath(
        string root,
        IReadOnlyDictionary<string, IReadOnlyDictionary<string, CanonicalRequirement>> canonicalRequirements,
        PostGateAmendmentCheckpoint checkpoint)
    {
        checkpoint.SchemaVersion.Should().Be(26);
        checkpoint.ProposedRequirementSuccessors.Should().Equal(
            ExactProposedDagSuccessors,
            "a proposed post-gate successor is a named exception, not a general duplicate-owner waiver");
        checkpoint.ApprovedPendingRequirementSuccessors.Should().Equal(
            ExactApprovedPendingDagSuccessors);
        checkpoint.ProposedRuntimeViewSuccessors.Should().Equal(ExactProposedRuntimeViewSuccessors);
        checkpoint.ProposedDagRunSuccessors.Should().Equal(ExactProposedDagRunSuccessors);
        checkpoint.ProposedDagFacadeSeamSuccessors.Should().Equal(ExactProposedDagFacadeSeamSuccessors);
        checkpoint.RequiredStages.Should().Equal(
            RequiredPostGateStages,
            "every late decision must re-enter each gate in the approved order");
        checkpoint.Amendments.Should().NotBeEmpty(
            "the known Section 7B post-gate decision must have a permanent record");
        checkpoint.Amendments.Select(item => item.Id).Should().OnlyHaveUniqueItems();
        checkpoint.Amendments
            .Select(item => $"{item.OwningChange}\0{item.Capability}")
            .Should().OnlyHaveUniqueItems();

        ValidateCompletedEphemeralRetention(root, PriorApprovedEphemeralFailureSettlementBlocks(root, canonicalRequirements), checkpoint);

        foreach (var amendment in checkpoint.Amendments)
        {
            amendment.Id.Should().NotBeNullOrWhiteSpace();
            amendment.OwningChange.Should().NotBeNullOrWhiteSpace();
            amendment.Capability.Should().NotBeNullOrWhiteSpace();

            var changeRoot = ResolveChangeRecord(root, amendment.OwningChange);
            var proposalPath = Path.Combine(changeRoot, "proposal.md");
            var capabilityKind = ReadDeclaredCapabilities(root, proposalPath)
                .Single(declared => string.Equals(
                    declared.Name,
                    amendment.Capability,
                    StringComparison.Ordinal))
                .Kind;
            var specPath = Path.Combine(changeRoot, "specs", amendment.Capability, "spec.md");
            var amendmentRequirements = ReadDeltaRequirements(
                root,
                amendment.OwningChange,
                amendment.Capability,
                capabilityKind,
                specPath);
            var requirementIdentities = amendmentRequirements
                .Select(requirement => requirement.Requirement)
                .Order(StringComparer.Ordinal)
                .ToArray();
            amendment.RequirementIdentities.Should().HaveCount(amendment.DeclaredRequirementCount);
            amendment.RequirementIdentities.Should().OnlyHaveUniqueItems();
            requirementIdentities.Should().Equal(
                amendment.RequirementIdentities.Order(StringComparer.Ordinal),
                "the permanent post-gate record must bind the exact requirement identities " +
                "from either the active or dated archived owning change");
            var amendmentRows = amendmentRequirements
                .Select(requirement => ClassifyPostGateProvenance(root,
                    canonicalRequirements,
                    requirement,
                    checkpoint))
                .ToArray();
            amendmentRows.Count(row => row.State is
                    ProvenanceState.PendingAddition or
                    ProvenanceState.PendingAddedCanonicalConflict or
                    ProvenanceState.PendingModification or
                    ProvenanceState.PendingRemoval)
                .Should().Be(
                    amendment.PendingCanonicalOperationCount,
                    "the post-gate record must not conceal unresolved canonical operations");

            ValidateTaskReference(root, amendment.OriginalApprovalTask);
            ValidateTaskReference(root, amendment.OriginalCanonicalSyncTask);
            ValidateTaskReference(root, amendment.AmendmentApprovalTask);
            var canonicalTask = ValidateTaskReference(root, amendment.CanonicalReconciliationTask);
            var canonicalCountClaim =
                $"`{amendment.Capability}` ({amendment.PendingCanonicalOperationCount})";
            if (string.Equals(
                    amendment.CanonicalReconciliationTask.ExpectedState,
                    CompleteTaskState,
                    StringComparison.Ordinal))
            {
                canonicalTask.Should().MatchRegex(
                    $@"(?s)\*\*Completed:\*\*.*?{Regex.Escape(canonicalCountClaim)}",
                    "a completed canonical reconciliation must record its exact resulting pending count in the completion statement");
            }
            else
            {
                canonicalTask.Should().Contain(
                    canonicalCountClaim,
                    "an open canonical reconciliation must name the exact capability and pending count");
            }

            var numberedTask = ValidateTaskReference(root, amendment.NumberedRequirementTask);
            amendment.NumberedRequirementPaths.Should().NotBeEmpty();
            ValidateOwnedPaths(root, numberedTask, amendment.NumberedRequirementPaths);

            var acceptanceTask = ValidateTaskReference(root, amendment.AcceptanceCriteriaTask);
            amendment.AcceptanceCriteriaPaths.Should().NotBeEmpty();
            ValidateOwnedPaths(root, acceptanceTask, amendment.AcceptanceCriteriaPaths);

            amendment.ImplementationTaskCount.Should().BeGreaterThan(0);
            amendment.ImplementationTasks.Should().HaveCount(
                amendment.ImplementationTaskCount,
                "every implementation task in the approved amendment range must remain pinned");
            amendment.ImplementationTasks
                .Select(reference => $"{reference.Change}\0{reference.Task}")
                .Should().OnlyHaveUniqueItems();
            foreach (var implementationTask in amendment.ImplementationTasks)
            {
                ValidateTaskReference(root, implementationTask);
            }

            ValidateTaskReference(root, amendment.RefreezeTask);
            amendment.ExecutableEvidencePaths.Should().NotBeEmpty();
            amendment.ExecutableEvidencePaths.Should().OnlyHaveUniqueItems();
            foreach (var evidencePath in amendment.ExecutableEvidencePaths)
            {
                RequireNonEmptyFile(root, evidencePath, "post-gate executable evidence");
            }

            RequireApprovalEvidence(
                root,
                amendment.AmendmentApprovalEvidencePath,
                amendment.AmendmentApprovalTask.Task);
            RequireNonEmptyFile(root, amendment.RefreezeEvidencePath, "post-gate refreeze evidence");
            RequireApprovalEvidence(
                root,
                amendment.IndependentApprovalEvidencePath,
                amendment.RefreezeTask.Task);
        }

        var artifactPath = RequireNonEmptyFile(
            root,
            checkpoint.ArtifactPath,
            "post-gate amendment artifact");
        var normalizedArtifact = NormalizeLineEndings(File.ReadAllText(artifactPath));
        Sha256(normalizedArtifact).Should().Be(
            checkpoint.ArtifactNormalizedSha256,
            "the human-readable post-gate amendment path must remain byte-accountable");
        foreach (var stage in RequiredPostGateStages)
        {
            normalizedArtifact.Should().Contain($"`{stage}`");
        }

        foreach (var amendment in checkpoint.Amendments)
        {
            normalizedArtifact.Should().Contain($"`{amendment.Id}`");
            normalizedArtifact.Should().Contain(
                $"`{amendment.Capability}` ({amendment.DeclaredRequirementCount})");
            normalizedArtifact.Should().Contain(
                $"exactly {amendment.ImplementationTaskCount} reshape tasks",
                "the human-readable record must pin the implementation-task count independently of the task array");
        }
    }

    // Completion retains each approved phase and binds the final merge and verdict through Git.
    private static void ValidateCompletedEphemeralRetention(
        string root,
        IReadOnlyDictionary<string, IReadOnlyDictionary<string, CanonicalRequirement>> canonical,
        PostGateAmendmentCheckpoint checkpoint)
    {
        const string change = "add-ephemeral-terminal-retention";
        const string artifact = "openspec/changes/add-ephemeral-terminal-retention/artifacts/";
        var evidence = checkpoint.EphemeralRetentionContractEvidence;
        evidence.CheckpointCommit.Should().Be("5501cade3b9fdede14ac61421d26b8f4b0b6e0ec");
        evidence.CheckpointParent.Should().Be("370b239402c8974a45fc0a54f539a823ab470cf4");
        evidence.CheckpointTree.Should().Be("9881d97d63ded744141d8994a1759580bbe061c2");
        evidence.ApprovalEvidenceCommit.Should().Be("3a0879629c2b3591023ce5b3cac984beb7c00181");
        evidence.VerdictPath.Should().Be(artifact + "contract-r1-independent-review-verdict-2026-10-16.md");
        evidence.VerdictSha256.Should().Be("c642b8152a6188443a72dca6da9a7073d3b60fed4b448c223eedd6ae258c17a9");
        RunGit(root, "rev-parse", evidence.CheckpointCommit + "^").StandardOutput.Trim()
            .Should().Be(evidence.CheckpointParent);
        RunGit(root, "rev-parse", evidence.CheckpointCommit + "^{tree}").StandardOutput.Trim()
            .Should().Be(evidence.CheckpointTree);
        RunGit(root, "rev-parse", evidence.ApprovalEvidenceCommit + "^").StandardOutput.Trim()
            .Should().Be(evidence.CheckpointCommit);
        RunGit(root, "diff-tree", "--no-commit-id", "--name-only", "-r", evidence.ApprovalEvidenceCommit)
            .StandardOutput.Trim().Should().Be(evidence.VerdictPath);
        var verdictBytes = File.ReadAllBytes(RequireNonEmptyFile(root, evidence.VerdictPath, "contract verdict"));
        Convert.ToHexString(SHA256.HashData(verdictBytes)).ToLowerInvariant().Should().Be(evidence.VerdictSha256);
        ReadGitBlob(root, evidence.ApprovalEvidenceCommit, evidence.VerdictPath).Should().Equal(verdictBytes);
        Encoding.UTF8.GetString(verdictBytes).Should().Contain("## Verdict: APPROVE");
        evidence.ArtifactPath.Should().Be(artifact + "task-2-1-amendment-registry-2026-10-16.md");
        evidence.ArtifactNormalizedSha256.Should().Be("de760a4a62c6809e15b8cca9258d74e8b89a2a6d163df555e5a8e521170b9ea9");
        Sha256(NormalizeLineEndings(File.ReadAllText(RequireNonEmptyFile(root, evidence.ArtifactPath,
            "source-pending amendment record")))).Should().Be(evidence.ArtifactNormalizedSha256);

        ValidateEphemeralRetentionCanonicalEvidence(root, checkpoint);
        ValidateEphemeralRetentionOwnershipEvidence(root, checkpoint);
        ValidateEphemeralRetentionPolicyEvidence(root, checkpoint);
        ValidateEphemeralRetentionFinalEvidence(root, checkpoint);

        checkpoint.SourcePendingAmendments.Select(item => item.Capability).Should().Equal(
            "developer-facing-surface", "management-and-querying");
        foreach (var amendment in checkpoint.SourcePendingAmendments)
        {
            amendment.Id.Should().Be("ephemeral-retention-" + amendment.Capability);
            amendment.OwningChange.Should().Be(change);
            amendment.Stage.Should().Be(CompletePostGateStage);
            amendment.OwnershipApprovalEvidencePath.Should().Be(checkpoint.EphemeralRetentionOwnershipEvidence.VerdictPath);
            amendment.PendingCanonicalOperationCount.Should().Be(0);
            amendment.CanonicalApprovalEvidencePath.Should().Be(checkpoint.EphemeralRetentionCanonicalEvidence.VerdictPath);
            amendment.SourceApprovalEvidencePath.Should().Be(checkpoint.EphemeralRetentionFinalEvidence.VerdictPath);
            amendment.AuthoringCompanionDisposition.Should().Be("ExcludedNoHostingDeclarations");
            amendment.ContractApprovalTask.Should().Be("1.3");
            amendment.ContractCheckpointTask.Should().Be("1.4");
            amendment.CanonicalPreparationTask.Should().Be("2.1");
            amendment.CanonicalReviewTask.Should().Be("2.2");
            ValidateTaskReference(root, new(change, amendment.ContractApprovalTask, CompleteTaskState));
            ValidateTaskReference(root, new(change, amendment.ContractCheckpointTask, CompleteTaskState));
            ValidateTaskReference(root, new(change, amendment.CanonicalPreparationTask, CompleteTaskState));
            var reviewTask = ValidateTaskReference(root, new(change, amendment.CanonicalReviewTask, CompleteTaskState));
            amendment.SourceTasks.Should().Equal("3.1", "3.2", "3.3", "4.1", "4.2", "4.3", "4.4", "4.5", "5.1", "5.2", "5.3");
            foreach (var task in amendment.SourceTasks)
            {
                ValidateTaskReference(root, new(change, task, CompleteTaskState));
            }

            string[] expected = amendment.Capability == "developer-facing-surface"
                ? ["Ephemeral terminal retention policy is explicit and host-owned"]
                : ["Ephemeral terminal retention requires physical settlement",
                   "Ephemeral terminal retention retires one complete ownership unit",
                   "Retired ephemeral handles have deterministic outcomes",
                   "Ephemeral start idempotency expires with atomic retirement"];
            amendment.RequirementIdentities.Should().Equal(expected);
            amendment.DeclaredRequirementCount.Should().Be(expected.Length);
            var deltaPath = Path.Combine(ResolveChangeRecord(root, change), "specs", amendment.Capability, "spec.md");
            var requirements = ReadDeltaRequirements(root, change, amendment.Capability, CapabilityKind.Modified, deltaPath);
            requirements.Select(item => item.Requirement).Should().Equal(expected);
            foreach (var requirement in requirements)
            {
                requirement.Operation.Should().Be(RequirementOperation.Added);
                canonical[amendment.Capability][requirement.Requirement].Block.Should().Be(requirement.Block);
            }

            string[] numberedPaths = amendment.Capability == "developer-facing-surface"
                ? ["docs/specs/10-provider-model-and-extensibility.md",
                   "docs/specs/17-selected-mode-capability-matrix.md"]
                : ["docs/specs/02-lessons-from-prior-art.md",
                   "docs/specs/03-domain-model-and-glossary.md",
                   "docs/specs/04-requirements-core-runtime.md",
                   "docs/specs/06-requirements-durable-execution.md",
                   "docs/specs/09-requirements-management-operations.md",
                   "docs/specs/10-provider-model-and-extensibility.md",
                   "docs/specs/11-non-functional-requirements.md",
                   "docs/specs/13-phasing-and-open-questions.md",
                   "docs/specs/15-requirements-observability-otel.md",
                   "docs/specs/17-selected-mode-capability-matrix.md"];
            amendment.NumberedRequirementPaths.Should().Equal(numberedPaths);
            amendment.AcceptanceCriteriaPaths.Should().Equal("docs/specs/12-acceptance-criteria.md");
            ValidateOwnedPaths(root, reviewTask, amendment.NumberedRequirementPaths);
            ValidateOwnedPaths(root, reviewTask, amendment.AcceptanceCriteriaPaths);
        }
    }

    private static void ValidateEphemeralRetentionOwnershipEvidence(string root, PostGateAmendmentCheckpoint checkpoint)
    {
        var evidence = checkpoint.EphemeralRetentionOwnershipEvidence;
        evidence.Should().Be(new EphemeralRetentionOwnershipEvidence(
            "c1459cc427c77a8b0c7b3b52b81878e1c8c50ab9", "ef88957af4c41bf18def689ba81c71e1a1d18696",
            "e4cf5a0651d9324ae1a0ed8dff735d3f8978aeee", "0b33d02b47d03bddf0958c5d63052f32d0b2b8e6",
            "openspec/changes/add-ephemeral-terminal-retention/artifacts/task-3-3-ownership-independent-review-verdict-2026-10-17.md",
            "ecfc02f215274d7527c119316729aa96d0b7f223dfb9453b38dc1524ff9bfbcd"));
        var parent = RunGit(root, "rev-list", "--parents", "-n", "1", evidence.CheckpointCommit);
        parent.ExitCode.Should().Be(0);
        parent.StandardOutput.Trim().Should().Be(evidence.CheckpointCommit + " " + evidence.CheckpointParent);
        var tree = RunGit(root, "rev-parse", evidence.CheckpointCommit + "^{tree}");
        tree.ExitCode.Should().Be(0); tree.StandardOutput.Trim().Should().Be(evidence.CheckpointTree);
        var child = RunGit(root, "rev-list", "--parents", "-n", "1", evidence.ApprovalEvidenceCommit);
        child.ExitCode.Should().Be(0); child.StandardOutput.Trim().Should().Be(evidence.ApprovalEvidenceCommit + " " + evidence.CheckpointCommit);
        var changed = RunGit(root, "diff-tree", "--no-commit-id", "--name-status", "-r", evidence.ApprovalEvidenceCommit);
        changed.ExitCode.Should().Be(0); changed.StandardOutput.Trim().Should().Be("A\t" + evidence.VerdictPath);
        RunGit(root, "merge-base", "--is-ancestor", evidence.ApprovalEvidenceCommit, "HEAD").ExitCode.Should().Be(0);
        var bytes = File.ReadAllBytes(RequireNonEmptyFile(root, evidence.VerdictPath, "ownership approval"));
        bytes.Should().HaveCount(7_867); Sha256(bytes).Should().Be(evidence.VerdictSha256);
        ReadGitBlob(root, evidence.ApprovalEvidenceCommit, evidence.VerdictPath).Should().Equal(bytes);
    }

    private static void ValidateEphemeralRetentionPolicyEvidence(string root, PostGateAmendmentCheckpoint checkpoint)
    {
        var evidence = checkpoint.EphemeralRetentionPolicyEvidence;
        evidence.Should().Be(new EphemeralRetentionOwnershipEvidence(
            "dd5dce34b93b976787eac6adfdcfbbbc24714ab1", "0b33d02b47d03bddf0958c5d63052f32d0b2b8e6",
            "09fd5669a00ef3feae38bdf97375950010df70eb", "8e10dd1c7fa8e5cc24f9491c80dd80ae01f80541",
            "openspec/changes/add-ephemeral-terminal-retention/artifacts/section-4-independent-review-verdict-2026-10-18.md",
            "112f844af0cb1d2a3ed511b9cc4bc7774894b17d540b9f8d8532b03ae8054ac8"));
        var parent = RunGit(root, "rev-list", "--parents", "-n", "1", evidence.CheckpointCommit);
        parent.ExitCode.Should().Be(0);
        parent.StandardOutput.Trim().Should().Be(evidence.CheckpointCommit + " " + evidence.CheckpointParent);
        var tree = RunGit(root, "rev-parse", evidence.CheckpointCommit + "^{tree}");
        tree.ExitCode.Should().Be(0); tree.StandardOutput.Trim().Should().Be(evidence.CheckpointTree);
        var child = RunGit(root, "rev-list", "--parents", "-n", "1", evidence.ApprovalEvidenceCommit);
        child.ExitCode.Should().Be(0); child.StandardOutput.Trim().Should().Be(evidence.ApprovalEvidenceCommit + " " + evidence.CheckpointCommit);
        var changed = RunGit(root, "diff-tree", "--no-commit-id", "--name-status", "-r", evidence.ApprovalEvidenceCommit);
        changed.ExitCode.Should().Be(0); changed.StandardOutput.Trim().Should().Be("A\t" + evidence.VerdictPath);
        RunGit(root, "merge-base", "--is-ancestor", evidence.ApprovalEvidenceCommit, "HEAD").ExitCode.Should().Be(0);
        var bytes = File.ReadAllBytes(RequireNonEmptyFile(root, evidence.VerdictPath, "policy approval"));
        bytes.Should().HaveCount(4_419); Sha256(bytes).Should().Be(evidence.VerdictSha256);
        ReadGitBlob(root, evidence.ApprovalEvidenceCommit, evidence.VerdictPath).Should().Equal(bytes);
    }

    private static void ValidateEphemeralRetentionFinalEvidence(string root, PostGateAmendmentCheckpoint checkpoint)
    {
        var evidence = checkpoint.EphemeralRetentionFinalEvidence;
        evidence.Should().Be(new EphemeralRetentionFinalEvidence(
            "805ae2d0e6513f50a226438866669a967ff9d758",
            "8e10dd1c7fa8e5cc24f9491c80dd80ae01f80541",
            "1c86c239fe11b893cc9bd526ce2cf64472323024",
            "d4ab4a057de82328de532ab460ddf7070a8ba03c",
            "1f31652b20f88b4c7046919d8ddd1edb9d3040ca",
            "openspec/changes/add-ephemeral-terminal-retention/artifacts/final-independent-review-verdict-2026-10-18.md",
            "cfb5c993aaa7067819ddc3e13abbef73766ec359d095f56e2ed8fe11beda80e5"));
        var parents = RunGit(root, "rev-list", "--parents", "-n", "1", evidence.CheckpointCommit);
        parents.ExitCode.Should().Be(0);
        parents.StandardOutput.Trim().Should().Be(evidence.CheckpointCommit + " " +
            evidence.CheckpointFirstParent + " " + evidence.CheckpointSecondParent);
        var tree = RunGit(root, "rev-parse", evidence.CheckpointCommit + "^{tree}");
        tree.ExitCode.Should().Be(0); tree.StandardOutput.Trim().Should().Be(evidence.CheckpointTree);
        var child = RunGit(root, "rev-list", "--parents", "-n", "1", evidence.ApprovalEvidenceCommit);
        child.ExitCode.Should().Be(0);
        child.StandardOutput.Trim().Should().Be(evidence.ApprovalEvidenceCommit + " " + evidence.CheckpointCommit);
        var changed = RunGit(root, "diff-tree", "--no-commit-id", "--name-status", "-r", evidence.ApprovalEvidenceCommit);
        changed.ExitCode.Should().Be(0); changed.StandardOutput.Trim().Should().Be("A\t" + evidence.VerdictPath);
        RunGit(root, "merge-base", "--is-ancestor", evidence.ApprovalEvidenceCommit, "HEAD").ExitCode.Should().Be(0);
        var bytes = File.ReadAllBytes(RequireNonEmptyFile(root, evidence.VerdictPath, "final approval"));
        bytes.Should().HaveCount(6_437); Sha256(bytes).Should().Be(evidence.VerdictSha256);
        ReadGitBlob(root, evidence.ApprovalEvidenceCommit, evidence.VerdictPath).Should().Equal(bytes);
    }

    private static void ValidateEphemeralRetentionCanonicalEvidence(
        string root, PostGateAmendmentCheckpoint checkpoint)
    {
        const string artifact = "openspec/changes/add-ephemeral-terminal-retention/artifacts/";
        var evidence = checkpoint.EphemeralRetentionCanonicalEvidence;
        evidence.Should().Be(new EphemeralRetentionCanonicalEvidence(
            "d1d3cf669e966a567155205715ebc53c398875d5",
            "f1eb86e31306d0aab88d8f84d38c925ef2eaf4c7",
            "83a08eaad4511500f482b7beace3a9455678a3ff",
            "3eee5165e94ef91a0a1ef6eb4ec4b80ae1ea528f",
            artifact + "task-2-1-transition-independent-review-verdict-2026-10-16.md",
            "67abed678ba58bd72411b79b5ab4276299689197f067123a84acf6f7a19d747a",
            artifact + "task-2-2-canonical-binding-2026-10-17.md",
            "9620df73d7809757833560bd51739186c2a58021b511a995dc49364b058b5698"));

        var parents = RunGit(root, "rev-list", "--parents", "-n", "1", evidence.CheckpointCommit);
        parents.ExitCode.Should().Be(0, "the canonical checkpoint must exist in Git");
        parents.StandardOutput.Trim().Should().Be(evidence.CheckpointCommit + " " + evidence.CheckpointParent);
        var tree = RunGit(root, "rev-parse", evidence.CheckpointCommit + "^{tree}");
        tree.ExitCode.Should().Be(0);
        tree.StandardOutput.Trim().Should().Be(evidence.CheckpointTree);
        var child = RunGit(root, "rev-list", "--parents", "-n", "1", evidence.ApprovalEvidenceCommit);
        child.ExitCode.Should().Be(0);
        child.StandardOutput.Trim().Should().Be(evidence.ApprovalEvidenceCommit + " " + evidence.CheckpointCommit,
            "the verdict must be the checkpoint's sole-parent direct child");
        var changed = RunGit(root, "diff-tree", "--no-commit-id", "--name-status", "-r", evidence.ApprovalEvidenceCommit);
        changed.ExitCode.Should().Be(0);
        changed.StandardOutput.Trim().Should().Be("A\t" + evidence.VerdictPath,
            "the direct child must only add the actual canonical verdict");
        RunGit(root, "merge-base", "--is-ancestor", evidence.ApprovalEvidenceCommit, "HEAD")
            .ExitCode.Should().Be(0, "this binding must retain the actual approval history");

        var bytes = File.ReadAllBytes(RequireNonEmptyFile(root, evidence.VerdictPath, "canonical verdict"));
        bytes.Should().HaveCount(14_826);
        Sha256(bytes).Should().Be(evidence.VerdictSha256);
        ReadGitBlob(root, evidence.ApprovalEvidenceCommit, evidence.VerdictPath).Should().Equal(bytes,
            "the working verdict must reproduce the committed verdict blob byte-for-byte");
        Encoding.UTF8.GetString(bytes).Should().Contain("## Verdict: APPROVE");
        Sha256(NormalizeLineEndings(File.ReadAllText(RequireNonEmptyFile(root, evidence.ArtifactPath,
            "canonical approval binding record")))).Should().Be(evidence.ArtifactNormalizedSha256);
    }

    private static void ValidateOwnedPaths(
        string root,
        string taskBlock,
        IEnumerable<string> paths)
    {
        foreach (var path in paths)
        {
            RequireNonEmptyFile(root, path, "post-gate normative evidence");
            taskBlock.Should().Contain(
                $"`{path}`",
                "the assigned task must name every post-gate normative target literally");
        }
    }

    private static string ValidateTaskReference(string root, PostGateTaskReference reference)
    {
        var changeRoot = ResolveChangeRecord(root, reference.Change);
        var taskLedgerPath = Path.Combine(changeRoot, "tasks.md");
        var taskLedger = File.ReadAllText(taskLedgerPath);
        var matches = Regex.Matches(
            taskLedger,
            $@"(?ms)^- \[(?<state>[ x])\] {Regex.Escape(reference.Task)}\b.*?(?=^- \[[ x]\] \d+\.\d+\b|\z)",
            RegexOptions.CultureInvariant);
        if (matches.Count != 1)
        {
            throw new InvalidDataException(
                $"Post-gate task reference '{reference.Change}:{reference.Task}' must resolve exactly once; " +
                $"found {matches.Count} in '{RelativePath(root, taskLedgerPath)}'.");
        }

        var actualState = string.Equals(
            matches[0].Groups["state"].Value,
            "x",
            StringComparison.Ordinal)
            ? CompleteTaskState
            : OpenTaskState;
        reference.ExpectedState.Should().BeOneOf(OpenTaskState, CompleteTaskState);
        actualState.Should().Be(
            reference.ExpectedState,
            "post-gate task-state transitions require an explicit reviewed fixture refreeze");
        return matches[0].Value;
    }

    internal static string ResolveChangeRecord(string root, string change)
    {
        var changesRoot = Path.Combine(root, "openspec", "changes");
        var activeRoot = Path.Combine(changesRoot, change);
        var archiveRoot = Path.Combine(changesRoot, "archive");
        var archivedRoots = Directory.Exists(archiveRoot)
            ? Directory
                .EnumerateDirectories(archiveRoot)
                .Where(path => Regex.IsMatch(GetDirectoryName(path),
                    $@"^\d{{4}}-\d{{2}}-\d{{2}}-{Regex.Escape(change)}$", RegexOptions.CultureInvariant))
            : [];
        var records = archivedRoots
            .Concat(Directory.Exists(activeRoot) ? [activeRoot] : [])
            .Order(StringComparer.Ordinal)
            .ToArray();
        if (records.Length != 1)
        {
            throw new InvalidDataException(
                $"Post-gate change '{change}' must have exactly one active or dated archived record; " +
                $"found {records.Length}: {string.Join(", ", records.Select(path => RelativePath(root, path)))}.");
        }

        return records[0];
    }

    private static string RequireNonEmptyFile(string root, string relativePath, string description)
    {
        relativePath.Should().NotBeNullOrWhiteSpace();
        var path = Path.Combine(root, relativePath.Replace('/', Path.DirectorySeparatorChar));
        File.Exists(path).Should().BeTrue($"{description} must exist at '{relativePath}'");
        new FileInfo(path).Length.Should().BeGreaterThan(0, $"{description} must not be empty");
        return path;
    }

    private const string V1ReleaseStatusEdits =
        "openspec/changes/reshape-developer-facing-interfaces/artifacts/task-9-release-status-edits.json";

    private const string Preview4ReleaseStatusEdits =
        "docs/releases/0.1.0-preview.4/documentation-edits.json";
    private const string Preview4ReleaseStatusSha256 =
        "da5593eccb787775c7c629b8339961efb49b06770df3949334abd9559bfacce3";

    private static JsonElement ReadV1ReleaseStatusEdits(string root) =>
        ReadReleaseStatusEdits(root, V1ReleaseStatusEdits,
            "7f3e682c33a2598e6b67b9fb768156b7617cb3ed3704e092949e4994965eb8a4");

    private static JsonElement ReadPreview4ReleaseStatusEdits(string root) =>
        ReadReleaseStatusEdits(root, Preview4ReleaseStatusEdits, Preview4ReleaseStatusSha256);

    private static JsonElement ReadReleaseStatusEdits(string root, string path, string expectedHash)
    {
        var text = NormalizeLineEndings(File.ReadAllText(Path.Combine(root, path)));
        Sha256(text).Should().Be(expectedHash);
        using var document = JsonDocument.Parse(text);
        return document.RootElement.Clone();
    }

    // Reverse the publication update only for exact documents, then check the entire prior chain.
    private static readonly Dictionary<string, string> PublishedRc1Hashes = new(StringComparer.Ordinal)
    {
        ["README.md"] = "5035c991cc0d69cd5647979d19b0f0737b5102896986a1285e1a44b65ec53825",
        ["docs/README.md"] = "6d41ce2576d8b75c9acaa498d45a6abe761b12e096726616b53517397d067469",
        ["docs/packages.md"] = "878621fe8947553ec75efee29e3c9c7469f9d2c14e03563ecc9dbdb5de98e21d",
        ["docs/production-readiness.md"] = "118ef988f8d2466a4b6bb1560115e72b709bf71806fd34d0dbc675745b0cb2c1"
    };

    // The examples guide supersedes the root README only. Keep the published RC1 digest intact.
    private const string BusinessExamplesReadmeSha256 =
        "a7dcfe1a5b0bd40b3bd8e9b09f93241c1d6dcfb184f0447e4c72fbfa34c2feb8";

    private const string PreRcReadmeSha256 =
        "ac156aaa9f5e35e2bb534c2749579c51e05bccfb3693b21f329ef52da56b02ed";

    private static string BeforePostRc1Guides(string root, string path, string current)
    {
        // Earlier projections can already carry the published guides.
        if ((path is "docs/production-readiness.md" or "docs/packages.md" or "README.md") &&
            current == NormalizeLineEndings(File.ReadAllText(Path.Combine(root, path))))
            current = OpenSpec24History.BeforeOwnership(path, current);
        if (path != "README.md") return current;
        if (Sha256(current) == PreRcReadmeSha256)
        {
            current = DagFacadeApprovedHistory.TextAt(root, "55074fe651b7b49707ca74003ddbd4ba588a127c", path);
            Sha256(current).Should().Be(BusinessExamplesReadmeSha256, "the runnable examples guide is pinned");
        }
        return Sha256(current) == BusinessExamplesReadmeSha256
            ? DagFacadeApprovedHistory.TextAt(root, "efe3c59ba290faa6f7f6a76bcdfa2b3b3406cb89", path)
            : current;
    }

    private static string BeforeRc1Publication(string root, string path, string current)
    {
        current = BeforePostRc1Guides(root, path, current);
        return PublishedRc1Hashes.TryGetValue(path, out var hash) && Sha256(current) == hash
            ? DagFacadeApprovedHistory.TextAt(root, "6252c359b2d4d34c03bea1de8214d326d73dfbfb", path)
            : current;
    }

    private const string Rc1ReadmeSha256 =
        "ae6f8d8941f2f6771fd1fdc8566c77e35c8ca95daa3acc1bd7fc8115a200e969";

    private static string BeforeV1ReleaseStatus(string root, string path, string current)
    {
        current = BeforeRc1Publication(root, path, current);
        // Earlier projections can already have removed this update.
        if (path == "README.md" && Sha256(current) == Rc1ReadmeSha256)
            current = DagFacadeApprovedHistory.TextAt(root, "461d5ed2902c2424968c2b3864326f9f5244d669", path);

        if (path is not ("README.md" or "docs/README.md" or
            "docs/active-implementation-index.md" or "docs/end-to-end-plan.md" or
            "docs/implementation/developer-facing-interface-refactor-phased-plan-2026-07-14.md" or "docs/packages.md" or
            "docs/production-readiness.md" or "docs/project-technical-overview.md" or
            "docs/specs/17-selected-mode-capability-matrix.md"))
            return current;

        current = BeforePreview4ReleaseStatus(root, path, current);
        return ReverseReleaseStatusEdits(current, ReadV1ReleaseStatusEdits(root).GetProperty(path));
    }

    private static string BeforePreview4ReleaseStatus(string root, string path, string current) =>
        ReadPreview4ReleaseStatusEdits(root).TryGetProperty(path, out var edits)
            ? ReverseReleaseStatusEdits(current, edits)
            : current;

    private static string ReverseReleaseStatusEdits(string current, JsonElement edits)
    {
        foreach (var edit in edits.EnumerateArray())
        {
            var after = edit.GetProperty("after").GetString()!;
            if (!current.Contains(after, StringComparison.Ordinal)) continue;
            current.Split(after, StringSplitOptions.None).Should().HaveCount(2);
            current = current.Replace(after, edit.GetProperty("before").GetString()!, StringComparison.Ordinal);
        }
        return current;
    }

    private static void ValidateV1ReleaseStatus(string root)
    {
        foreach (var (path, hash) in PublishedRc1Hashes)
        {
            var current = NormalizeLineEndings(File.ReadAllText(Path.Combine(root, path)));
            if (path == "README.md")
                Sha256(OpenSpec24History.BeforeOwnership(path, current))
                    .Should().Be(PreRcReadmeSha256, "the pre-activation source and published package scopes are pinned");
            Sha256(BeforePostRc1Guides(root, path, current))
                .Should().Be(hash, $"the RC1 publication update for {path} is pinned");
        }

        string Prior(string path) => BeforeRc1Publication(root, path,
            NormalizeLineEndings(File.ReadAllText(Path.Combine(root, path))));
        Sha256(Prior("README.md"))
            .Should().Be(Rc1ReadmeSha256, "the RC1 guide must match the reviewed update");
        foreach (var row in ReadPreview4ReleaseStatusEdits(root).EnumerateObject())
        {
            var current = Prior(row.Name);
            ValidateReleaseStatusEdits(current, row.Value);
        }

        foreach (var row in ReadV1ReleaseStatusEdits(root).EnumerateObject())
        {
            var current = Prior(row.Name);
            ValidateReleaseStatusEdits(BeforePreview4ReleaseStatus(root, row.Name, current), row.Value);
        }
    }

    private static void ValidateReleaseStatusEdits(string current, JsonElement edits)
    {
        foreach (var edit in edits.EnumerateArray())
            current.Split(edit.GetProperty("after").GetString()!, StringSplitOptions.None).Should().HaveCount(2);
    }

    private static void RequireApprovalEvidence(
        string root,
        string relativePath,
        string task)
    {
        var path = RequireNonEmptyFile(root, relativePath, "post-gate independent approval evidence");
        var evidence = NormalizeLineEndings(File.ReadAllText(path));
        var taskPattern = $@"(?<![\d.]){Regex.Escape(task)}(?!\d|\.\d)";
        Regex.IsMatch($"task {task}.", taskPattern).Should().BeTrue(
            "sentence punctuation is not a longer task-number component");
        Regex.IsMatch($"task {task}1", taskPattern).Should().BeFalse(
            "a longer final numeric component is not the requested task");
        Regex.IsMatch($"task {task}.1", taskPattern).Should().BeFalse(
            "an additional numeric component is not the requested task");
        evidence.Should().MatchRegex(
            taskPattern,
            "post-gate approval evidence must identify its owning task");
        evidence.Should().MatchRegex(
            @"(?mi)^(?:\*\*Verdict:\*\*[ \t]*(?:APPROVE|\*\*APPROVE\*\*)|\*\*APPROVE\*\*)[ \t]*$",
            "post-gate approval evidence must carry an explicit approving verdict");
    }

    private static void ValidateHistoricalCanonicalRemovals(
        string root,
        IEnumerable<ProvenanceRow> rows,
        OpenSpecProvenanceCheckpoint checkpoint)
    {
        var synchronizedRemovals = rows
            .Where(row =>
                row.Requirement.Operation == RequirementOperation.Removed &&
                row.State == ProvenanceState.Synchronized)
            .Select(row => new HistoricalRemovalIdentity(
                row.Requirement.Capability,
                row.Requirement.Requirement))
            .OrderBy(item => $"{item.Capability}\0{item.Requirement}", StringComparer.Ordinal)
            .ToArray();
        var recordedRemovals = checkpoint.HistoricalCanonicalRemovals
            .Select(item => new HistoricalRemovalIdentity(item.Capability, item.Requirement))
            .OrderBy(item => $"{item.Capability}\0{item.Requirement}", StringComparer.Ordinal)
            .ToArray();
        ValidateHistoricalRemovalCatalogSemantics();
        RequireActiveRemovalsAreCataloged(
            new ActiveSynchronizedRemovalSet(synchronizedRemovals),
            new PermanentHistoricalRemovalCatalog(recordedRemovals));

        checkpoint.HistoricalCanonicalSourceCommit.Should().Be(
            HistoricalCanonicalSourceCommit,
            "the reviewed historical source anchor is part of the executable contract");
        checkpoint.HistoricalCanonicalRemovalCatalogSha256.Should().Be(
            HistoricalCanonicalRemovalCatalogSha256,
            "the embedded removal catalog must be pinned independently of its fixture values");
        var catalog = string.Join(
            '\n',
            checkpoint.HistoricalCanonicalRemovals
                .OrderBy(item => $"{item.Capability}\0{item.Requirement}", StringComparer.Ordinal)
                .Select(item => string.Join(
                    '\t',
                    checkpoint.HistoricalCanonicalSourceCommit,
                    item.SourcePath,
                    item.Capability,
                    item.Requirement,
                    item.CanonicalBlockSha256))) + "\n";
        Sha256(catalog).Should().Be(
            HistoricalCanonicalRemovalCatalogSha256,
            "a fixture-local block/hash pair must not be self-attesting");

        var historicalSources = TryReadHistoricalSources(
            root,
            checkpoint.HistoricalCanonicalSourceCommit,
            checkpoint.HistoricalCanonicalRemovals.Select(item => item.SourcePath));

        foreach (var evidence in checkpoint.HistoricalCanonicalRemovals)
        {
            evidence.SourcePath.Should().Be(
                $"openspec/specs/{evidence.Capability}/spec.md",
                "historical removal evidence must name its canonical capability source");
            evidence.CanonicalBlockSha256.Should().MatchRegex("^[0-9a-f]{64}$");
            evidence.CanonicalBlock.Should().NotBeNullOrWhiteSpace();
            var normalizedBlock = NormalizeLineEndings(evidence.CanonicalBlock);
            var historicalRequirements = ReadRequirementBlocks(
                normalizedBlock.Split('\n'),
                $"embedded historical evidence for {evidence.Capability}",
                isDelta: false);
            historicalRequirements.Should().ContainSingle(
                "each historical-removal fixture entry must embed exactly one canonical requirement block");
            var historicalBlock = historicalRequirements[0];
            historicalBlock.Requirement.Should().Be(
                evidence.Requirement,
                "the embedded canonical block heading must identify its removal record");
            historicalBlock.Block.Should().Be(
                normalizedBlock,
                "the embedded evidence must not contain unhashed preamble or trailing content");

            Sha256(historicalBlock.Block).Should().Be(
                evidence.CanonicalBlockSha256,
                "the fixture must retain the exact reviewed historical canonical requirement block even when Git history is rewritten");

            if (historicalSources is not null)
            {
                var sourceRequirements = ReadRequirementBlocks(
                    NormalizeLineEndings(historicalSources[evidence.SourcePath]).Split('\n'),
                    $"{checkpoint.HistoricalCanonicalSourceCommit}:{evidence.SourcePath}",
                    isDelta: false);
                var sourceRequirement = sourceRequirements.SingleOrDefault(requirement =>
                    string.Equals(
                        requirement.Requirement,
                        evidence.Requirement,
                        StringComparison.Ordinal));
                sourceRequirement.Should().NotBeNull(
                    "the recorded source commit must contain every historical canonical heading");
                sourceRequirement!.Block.Should().Be(
                    historicalBlock.Block,
                    "embedded removal evidence must reproduce the canonical block at its source commit");
            }
        }
    }

    private static void RequireActiveRemovalsAreCataloged(
        ActiveSynchronizedRemovalSet activeRemovals,
        PermanentHistoricalRemovalCatalog permanentCatalog)
    {
        permanentCatalog.Entries.Should().HaveCount(
            HistoricalCanonicalRemovalCatalogCount,
            "the permanent historical-removal catalog must retain reviewed entries after their owning deltas are archived");
        RequireActiveRemovalSubset(activeRemovals, permanentCatalog);
    }

    private static void RequireActiveRemovalSubset(
        ActiveSynchronizedRemovalSet activeRemovals,
        PermanentHistoricalRemovalCatalog permanentCatalog)
    {
        activeRemovals.Entries.Should().BeSubsetOf(
            permanentCatalog.Entries,
            "every currently synchronized removal must have exact immutable canonical-history evidence, while archived removal evidence remains permanently cataloged");
    }

    private static void ValidateHistoricalRemovalCatalogSemantics()
    {
        var active = new HistoricalRemovalIdentity("active-capability", "Active requirement");
        var archived = new HistoricalRemovalIdentity("archived-capability", "Archived requirement");
        RequireActiveRemovalSubset(
            new ActiveSynchronizedRemovalSet([active]),
            new PermanentHistoricalRemovalCatalog([active, archived]));
    }

    private static IReadOnlyDictionary<string, string>? TryReadHistoricalSources(
        string root,
        string commit,
        IEnumerable<string> sourcePaths)
    {
        commit.Should().MatchRegex("^[0-9a-f]{40}$");
        var commitProbe = RunGit(root, "cat-file", "-e", $"{commit}^{{commit}}");
        if (commitProbe.ExitCode != 0)
        {
            return null;
        }

        return sourcePaths
            .Distinct(StringComparer.Ordinal)
            .ToDictionary(
                sourcePath => sourcePath,
                sourcePath =>
                {
                    var result = RunGit(root, "show", $"{commit}:{sourcePath}");
                    result.ExitCode.Should().Be(
                        0,
                        "historical canonical source '{0}:{1}' must be readable; git reported {2}",
                        commit,
                        sourcePath,
                        result.StandardError);
                    return result.StandardOutput;
                },
                StringComparer.Ordinal);
    }

    private static GitResult RunGit(string root, params string[] arguments)
    {
        var startInfo = new ProcessStartInfo("git")
        {
            WorkingDirectory = root,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        foreach (var argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        using var process = Process.Start(startInfo) ??
            throw new InvalidOperationException("Unable to start git for OpenSpec provenance validation.");
        var standardOutput = process.StandardOutput.ReadToEndAsync();
        var standardError = process.StandardError.ReadToEndAsync();
        process.WaitForExit();
        return new GitResult(
            process.ExitCode,
            standardOutput.GetAwaiter().GetResult(),
            standardError.GetAwaiter().GetResult());
    }

    private static string[] DiscoverTask52ContentMaterializationCommits(
        string root,
        ReviewManifestProvenanceEntry task51,
        ReviewManifestProvenanceEntry task52)
    {
        var canonicalPaths = task52.HistoricalDirtyContentRecordRows
            .Select(row => row.Path)
            .Where(path => path.StartsWith("openspec/specs/", StringComparison.Ordinal))
            .Order(StringComparer.Ordinal)
            .ToArray();
        canonicalPaths.Should().Equal(Task52CanonicalSpecPaths);

        var upperBound = task51.ApprovalEvidenceCommit is null
            ? "HEAD"
            : $"{task51.ApprovalEvidenceCommit}^";
        var historyArguments = new List<string>
        {
            "log",
            "--format=%H",
            $"{task52.BaseCommit}..{upperBound}",
            "--"
        };
        historyArguments.AddRange(canonicalPaths);
        var history = RunGit(root, [.. historyArguments]);
        history.ExitCode.Should().Be(0);

        var candidates = new List<string>();
        foreach (var commitId in NormalizeLineEndings(history.StandardOutput)
                     .Split('\n', StringSplitOptions.RemoveEmptyEntries)
                     .Distinct(StringComparer.Ordinal))
        {
            var parent = RunGit(root, "rev-parse", $"{commitId}^");
            if (parent.ExitCode != 0)
            {
                continue;
            }

            var changedPaths = ReadCommittedPaths(root, parent.StandardOutput.Trim(), commitId);
            if (!TouchesAnyOwnedCanonicalPath(changedPaths, canonicalPaths))
            {
                continue;
            }

            candidates.Add(commitId);
        }

        return candidates
            .Order(StringComparer.Ordinal)
            .ToArray();
    }

    private static void ValidateTask52ContentDiscoverySemantics()
    {
        TouchesAnyOwnedCanonicalPath(
                ["openspec/specs/quality-and-verification/spec.md"],
                Task52CanonicalSpecPaths)
            .Should().BeTrue(
                "a split Task 5.2 landing that touches only one owned capability must be discovered");
        TouchesAnyOwnedCanonicalPath(
                ["openspec/specs/workflow-contracts/spec.md"],
                Task52CanonicalSpecPaths)
            .Should().BeFalse(
                "unowned canonical paths must not be classified as Task 5.2 content");
    }

    private static bool TouchesAnyOwnedCanonicalPath(
        IEnumerable<string> changedPaths,
        IEnumerable<string> canonicalPaths)
    {
        var changed = changedPaths.ToHashSet(StringComparer.Ordinal);
        return canonicalPaths.Any(changed.Contains);
    }

    private static void ValidateReviewManifestProvenance(
        string root,
        ReviewManifestProvenanceEntry entry)
    {
        var requestPath = Path.Combine(
            root,
            entry.RequestPath.Replace('/', Path.DirectorySeparatorChar));
        File.Exists(requestPath).Should().BeTrue(
            "the review request recorded for Task {0} must exist",
            entry.Task);
        var request = NormalizeLineEndings(File.ReadAllText(requestPath));
        request.Should().Contain(Path.GetFileName(entry.ManifestPath));
        entry.HistoricalDirtyContentRecordBytes.Should().BePositive();
        entry.HistoricalDirtyContentRecordSha256.Should().MatchRegex("^[0-9a-f]{64}$");
        if (entry.CheckpointCommit is null)
        {
            entry.CheckpointBlobContentRecordBytes.Should().BeNull();
            entry.CheckpointBlobContentRecordSha256.Should().BeNull();
        }
        else
        {
            entry.CheckpointBlobContentRecordBytes.Should().NotBeNull();
            entry.CheckpointBlobContentRecordSha256.Should().MatchRegex("^[0-9a-f]{64}$");
        }

        if (entry.ReviewedTargetCommit is null)
        {
            entry.ReviewedTargetTree.Should().BeNull();
        }
        else
        {
            entry.ReviewedTargetTree.Should().MatchRegex("^[0-9a-f]{40}$");
            var reviewedCommit = RunGit(
                root,
                "cat-file",
                "-e",
                $"{entry.ReviewedTargetCommit}^{{commit}}");
            reviewedCommit.ExitCode.Should().Be(0, "the exact reviewed target must exist");
            var reviewedTree = RunGit(root, "rev-parse", $"{entry.ReviewedTargetCommit}^{{tree}}");
            reviewedTree.ExitCode.Should().Be(0);
            reviewedTree.StandardOutput.Trim().Should().Be(
                entry.ReviewedTargetTree,
                "the exact reviewed target tree must remain immutable");
        }

        var manifest = ReadReviewManifest(root, entry.ManifestPath);
        manifest.Bytes.Should().HaveCount(entry.ManifestBytes);
        manifest.Lines.Should().HaveCount(entry.LineCount);
        Sha256(manifest.Bytes).Should().Be(entry.ManifestSha256);
        manifest.Lines.Should().OnlyContain(
            line => Regex.IsMatch(
                line,
                @"^[ MADRCU?!]{2} .+$",
                RegexOptions.CultureInvariant),
            "review manifests must contain exact two-character porcelain statuses and paths");
        manifest.Lines.Should().OnlyHaveUniqueItems();

        entry.HistoricalDirtyContentRecordRows.Should().HaveCount(
            entry.LineCount,
            "every frozen manifest entry must retain its exact historical byte evidence");
        entry.HistoricalDirtyContentRecordRows
            .Select(row => $"{row.Status} {row.Path}")
            .Should()
            .Equal(
                manifest.Lines,
                "historical content rows must bind one-to-one to the frozen manifest in its disclosed order");
        entry.HistoricalDirtyContentRecordRows.Should().OnlyHaveUniqueItems(
            row => $"{row.Status}\t{row.Path}");
        entry.HistoricalDirtyContentRecordRows.Should().OnlyContain(row =>
            Regex.IsMatch(row.Status, "^[ MADRCU?!]{2}$", RegexOptions.CultureInvariant) &&
            !string.IsNullOrWhiteSpace(row.Path) &&
            !row.Path.Contains('\\', StringComparison.Ordinal) &&
            row.Bytes > 0 &&
            Regex.IsMatch(row.Sha256, "^[0-9a-f]{64}$", RegexOptions.CultureInvariant));
        var historicalContentRecord = BuildHistoricalContentRecord(
            entry.HistoricalDirtyContentRecordRows);
        Encoding.UTF8.GetByteCount(historicalContentRecord).Should().Be(
            entry.HistoricalDirtyContentRecordBytes);
        Sha256(historicalContentRecord).Should().Be(
            entry.HistoricalDirtyContentRecordSha256,
            "the published historical content anchor must be recomputed from its exact recorded rows");

        var rowsByPath = entry.HistoricalDirtyContentRecordRows.ToDictionary(
            row => row.Path,
            StringComparer.Ordinal);
        entry.CurrentWorktreeMatchPaths.Should().OnlyHaveUniqueItems();
        var maximalCurrentWorktreeMatches = entry.HistoricalDirtyContentRecordRows
            .Where(row =>
            {
                var path = Path.Combine(
                    root,
                    row.Path.Replace('/', Path.DirectorySeparatorChar));
                if (!File.Exists(path))
                {
                    return false;
                }

                var bytes = File.ReadAllBytes(path);
                return bytes.Length == row.Bytes && Sha256(bytes) == row.Sha256;
            })
            .Select(row => row.Path)
            .ToArray();
        entry.CurrentWorktreeMatchPaths.Should().Equal(
            maximalCurrentWorktreeMatches,
            "current-worktree pins must be refreshed with {0} before every freeze and validation packet",
            ReviewManifestCurrentMatchRefreshScript);
        foreach (var currentPath in entry.CurrentWorktreeMatchPaths)
        {
            var currentBytes = File.ReadAllBytes(Path.Combine(
                root,
                currentPath.Replace('/', Path.DirectorySeparatorChar)));
            var historicalRow = rowsByPath[currentPath];
            currentBytes.Should().HaveCount(
                historicalRow.Bytes,
                "historical row '{0}' is still independently verifiable from the current worktree",
                currentPath);
            Sha256(currentBytes).Should().Be(
                historicalRow.Sha256,
                "historical row '{0}' is still independently verifiable from the current worktree",
                currentPath);
        }

        var pathSorted = manifest.Lines
            .OrderBy(ReviewManifestPath, StringComparer.Ordinal)
            .ToArray();
        var pathSortedBytes = Encoding.UTF8.GetBytes(string.Join('\n', pathSorted) + "\n");
        Sha256(pathSortedBytes).Should().Be(entry.PathSortedSha256);

        switch (entry.Disposition)
        {
            case "RawGitOrder":
                RequireRawReviewManifest(entry, manifest.Bytes);
                entry.ManifestSha256.Should().Be(entry.FrozenRawPorcelainSha256);
                entry.PathSortedSha256.Should().NotBe(
                    entry.FrozenRawPorcelainSha256,
                    "the checked-in regression must discriminate path sorting from Git-emitted raw order");
                Action validatePathSortedMutation = () =>
                    RequireRawReviewManifest(entry, pathSortedBytes);
                validatePathSortedMutation.Should().Throw<InvalidDataException>()
                    .WithMessage("*raw Git order*");
                break;
            case "SetOnlyPathSorted":
                entry.ManifestSha256.Should().Be(entry.PathSortedSha256);
                entry.ManifestSha256.Should().NotBe(
                    entry.FrozenRawPorcelainSha256,
                    "set-only evidence must never be presented as the raw porcelain anchor");
                break;
            default:
                throw new InvalidDataException(
                    $"Unsupported review manifest disposition '{entry.Disposition}'.");
        }
    }

    private static void RequireRawReviewManifest(
        ReviewManifestProvenanceEntry entry,
        byte[] candidateBytes)
    {
        var candidateSha256 = Sha256(candidateBytes);
        if (!string.Equals(
                candidateSha256,
                entry.FrozenRawPorcelainSha256,
                StringComparison.Ordinal))
        {
            throw new InvalidDataException(
                $"Task {entry.Task} review manifest must preserve raw Git order: expected " +
                $"{entry.FrozenRawPorcelainSha256}, found {candidateSha256}.");
        }
    }

    private static void ValidateRejectedReviewFreeze(
        string root,
        RejectedReviewFreeze freeze)
    {
        freeze.Disposition.Should().Be("RawGitOrder");
        freeze.BaseCommit.Should().MatchRegex("^[0-9a-f]{40}$");

        var requestPath = Path.Combine(
            root,
            freeze.RequestPath.Replace('/', Path.DirectorySeparatorChar));
        File.Exists(requestPath).Should().BeTrue();
        var requestBytes = File.ReadAllBytes(requestPath);
        requestBytes.Length.Should().Be(freeze.RequestBytes);
        Sha256(requestBytes).Should().Be(
            freeze.RequestSha256,
            "a rejected review request must remain byte-exact");
        NormalizeLineEndings(Encoding.UTF8.GetString(requestBytes)).Should().Contain(
            Path.GetFileName(freeze.RequestManifestPath),
            "the rejected review request must name the manifest that actually froze its target");

        var manifest = ReadReviewManifest(root, freeze.ManifestPath);
        manifest.Lines.Should().HaveCount(freeze.LineCount);
        manifest.Lines.Should().NotBeEmpty();
        manifest.Lines.Should().OnlyHaveUniqueItems();
        manifest.Lines.Should().OnlyContain(line => Regex.IsMatch(
            line,
            @"^[ MADRCU?!]{2} .+$",
            RegexOptions.CultureInvariant));
        manifest.Bytes.Length.Should().Be(freeze.ManifestBytes);
        Sha256(manifest.Bytes).Should().Be(
            freeze.ManifestSha256,
            "a rejected raw-order manifest must remain byte-exact");
        manifest.Bytes.Should().Equal(
            Encoding.UTF8.GetBytes(string.Join('\n', manifest.Lines) + "\n"),
            "a rejected raw-order manifest must remain LF-only with one final newline");

        var verdictPath = Path.Combine(
            root,
            freeze.VerdictPath.Replace('/', Path.DirectorySeparatorChar));
        File.Exists(verdictPath).Should().BeTrue();
        var verdictBytes = File.ReadAllBytes(verdictPath);
        verdictBytes.Length.Should().Be(freeze.VerdictBytes);
        Sha256(verdictBytes).Should().Be(
            freeze.VerdictSha256,
            "a rejected verdict must remain byte-exact");
        var verdictMatches = Regex.Matches(
            NormalizeLineEndings(Encoding.UTF8.GetString(verdictBytes)),
            @"(?mi)^\*\*Verdict(?::\*\*|:)[ \t]*(?:\*\*)?(APPROVE|REJECT)(?:\*\*)?[ \t]*$",
            RegexOptions.CultureInvariant);
        verdictMatches.Should().ContainSingle(
            "every rejected freeze must bind exactly one terminal verdict");
        verdictMatches[0].Groups[1].Value.Should().Be(
            "REJECT",
            "a rejected freeze cannot be relabeled as approved evidence");
    }
    private static void ValidateArchivedReviewFreeze(
        string root,
        ArchivedReviewFreeze freeze,
        IReadOnlyCollection<ReviewVerdictEvidence> verdictEvidence)
    {
        freeze.Disposition.Should().Be("RawGitOrder");
        freeze.Authority.Should().BeOneOf(IndependentReviewAuthority, OwnerAuthorizationAuthority);
        var authorityEvidence = verdictEvidence
            .Where(evidence => evidence.Path == freeze.AuthorityEvidencePath)
            .ToArray();
        authorityEvidence.Should().ContainSingle(
            "every archived freeze must bind one registered immutable authority verdict");
        authorityEvidence.Single().Verdict.Should().Be("APPROVE");
        if (freeze.Authority == IndependentReviewAuthority)
        {
            RequireIndependentReviewAuthority(freeze.Id, freeze.AuthorityEvidencePath);
        }
        else
        {
            RequireOwnerAuthorizationAuthority(freeze.Id, freeze.AuthorityEvidencePath);
        }
        freeze.BaseCommit.Should().MatchRegex("^[0-9a-f]{40}$");
        freeze.CheckpointCommit.Should().MatchRegex("^[0-9a-f]{40}$");
        freeze.CheckpointTree.Should().MatchRegex("^[0-9a-f]{40}$");

        var requestPath = Path.Combine(
            root,
            freeze.RequestPath.Replace('/', Path.DirectorySeparatorChar));
        File.Exists(requestPath).Should().BeTrue();
        NormalizeLineEndings(File.ReadAllText(requestPath)).Should().Contain(
            Path.GetFileName(freeze.ManifestPath));

        var manifest = ReadReviewManifest(root, freeze.ManifestPath);
        manifest.Lines.Should().HaveCount(freeze.LineCount);
        manifest.Lines.Should().NotBeEmpty();
        manifest.Lines.Should().OnlyHaveUniqueItems();
        manifest.Lines.Should().OnlyContain(line => Regex.IsMatch(
            line,
            @"^[ MADRCU?!]{2} .+$",
            RegexOptions.CultureInvariant));
        manifest.Bytes.Length.Should().Be(freeze.ManifestBytes);
        Sha256(manifest.Bytes).Should().Be(freeze.ManifestSha256);
        freeze.ManifestSha256.Should().Be(
            freeze.FrozenRawPorcelainSha256,
            "an archived raw-order freeze must preserve its original porcelain anchor");
        manifest.Bytes.Should().Equal(
            Encoding.UTF8.GetBytes(string.Join('\n', manifest.Lines) + "\n"),
            "an archived raw-order manifest must remain LF-only with one final newline");

        var pathSorted = manifest.Lines
            .OrderBy(ReviewManifestPath, StringComparer.Ordinal)
            .ToArray();
        var pathSortedBytes = Encoding.UTF8.GetBytes(string.Join('\n', pathSorted) + "\n");
        Sha256(pathSortedBytes).Should().Be(freeze.PathSortedSha256);
        freeze.PathSortedSha256.Should().NotBe(
            freeze.FrozenRawPorcelainSha256,
            "the archived regression must discriminate path sorting from Git-emitted raw order");

        var commit = RunGit(root, "cat-file", "-e", $"{freeze.CheckpointCommit}^{{commit}}");
        commit.ExitCode.Should().Be(0, "the archived reviewed checkpoint must exist");
        var parent = RunGit(root, "rev-parse", $"{freeze.CheckpointCommit}^");
        parent.ExitCode.Should().Be(0);
        parent.StandardOutput.Trim().Should().Be(freeze.BaseCommit);
        var tree = RunGit(root, "rev-parse", $"{freeze.CheckpointCommit}^{{tree}}");
        tree.ExitCode.Should().Be(0);
        tree.StandardOutput.Trim().Should().Be(freeze.CheckpointTree);
        ReadCommittedPaths(root, freeze.BaseCommit, freeze.CheckpointCommit)
            .Should()
            .Equal(
                manifest.Lines
                    .Select(ReviewManifestPath)
                    .Order(StringComparer.Ordinal),
                "the archived checkpoint must contain exactly its frozen manifest paths");

        freeze.ContentRecordExcludedPaths.Should().Equal(
            [ReviewManifestProvenanceFixture],
            "only the self-referential provenance fixture may be excluded from an archived content record");
        manifest.Lines.Select(ReviewManifestPath).Should().Contain(ReviewManifestProvenanceFixture);
        var contentRecordLines = manifest.Lines
            .Where(line => !freeze.ContentRecordExcludedPaths.Contains(
                ReviewManifestPath(line),
                StringComparer.Ordinal))
            .ToArray();
        var contentRecord = BuildCommittedContentRecord(
            root,
            freeze.CheckpointCommit,
            contentRecordLines);
        Encoding.UTF8.GetByteCount(contentRecord).Should().Be(freeze.ContentRecordBytes);
        Sha256(contentRecord).Should().Be(
            freeze.ContentRecordSha256,
            "the archived checkpoint must preserve its scoped content anchor");
    }

    private static void ValidateActiveReviewFreeze(
        string root,
        ActiveReviewFreeze freeze,
        IEnumerable<ReviewManifestProvenanceEntry> historicalEntries)
    {
        freeze.Disposition.Should().Be("RawGitOrder");
        historicalEntries.Select(entry => entry.Task).Should().NotContain(
            freeze.Task,
            "an active freeze becomes a historical entry only after its checkpoint commit exists");
        freeze.BaseCommit.Should().MatchRegex("^[0-9a-f]{40}$");

        var requestPath = Path.Combine(
            root,
            freeze.RequestPath.Replace('/', Path.DirectorySeparatorChar));
        File.Exists(requestPath).Should().BeTrue();
        NormalizeLineEndings(File.ReadAllText(requestPath)).Should().Contain(
            Path.GetFileName(freeze.ManifestPath));
        var manifest = ReadReviewManifest(root, freeze.ManifestPath);
        manifest.Lines.Should().NotBeEmpty();
        manifest.Lines.Should().OnlyHaveUniqueItems();
        manifest.Lines.Should().OnlyContain(line => Regex.IsMatch(
            line,
            @"^[ MADRCU?!]{2} .+$",
            RegexOptions.CultureInvariant));
        manifest.Bytes.Should().Equal(
            Encoding.UTF8.GetBytes(string.Join('\n', manifest.Lines) + "\n"),
            "an active raw-order manifest must be LF-only with one final newline");
        freeze.ContentRecordExcludedPaths.Should().Equal(
            [ReviewManifestProvenanceFixture],
            "only the self-referential provenance fixture may be excluded from the active content record");
        var manifestPaths = manifest.Lines.Select(ReviewManifestPath).ToArray();
        manifestPaths.Should().Contain(ReviewManifestProvenanceFixture);
        var contentRecordLines = manifest.Lines
            .Where(line => !freeze.ContentRecordExcludedPaths.Contains(
                ReviewManifestPath(line),
                StringComparer.Ordinal))
            .ToArray();
        contentRecordLines.Should().HaveCount(manifest.Lines.Length - 1);
        freeze.ContentRecordBytes.Should().BeGreaterThan(0);
        freeze.ContentRecordSha256.Should().MatchRegex("^[0-9a-f]{64}$");

        var head = RunGit(root, "rev-parse", "HEAD");
        head.ExitCode.Should().Be(0);
        var currentProjection = ReadCurrentCommitRealFreezeManifest(root);
        if (currentProjection.Length > 0)
        {
            head.StandardOutput.Trim().Should().Be(
                freeze.BaseCommit,
                "the dirty active freeze must remain on its declared immutable base");
            manifest.Lines.Should().Equal(
                currentProjection,
                "the active manifest must preserve the current commit-real porcelain in raw Git order");
            var worktreeContentRecord = BuildWorktreeContentRecord(root, contentRecordLines);
            Encoding.UTF8.GetByteCount(worktreeContentRecord).Should().Be(freeze.ContentRecordBytes);
            Sha256(worktreeContentRecord).Should().Be(
                freeze.ContentRecordSha256,
                "the active freeze must content-pin every target path except its self-referential fixture");
            return;
        }

        var parent = RunGit(root, "rev-parse", "HEAD^");
        parent.ExitCode.Should().Be(0);
        parent.StandardOutput.Trim().Should().Be(
            freeze.BaseCommit,
            "a clean active freeze must be the immediately committed reviewed checkpoint");
        var committedPaths = ReadCommittedPaths(root, freeze.BaseCommit, head.StandardOutput.Trim());
        manifest.Lines.Select(ReviewManifestPath)
            .Order(StringComparer.Ordinal)
            .Should()
            .Equal(
                committedPaths,
                "the checkpoint must contain exactly the active frozen manifest paths");
        var committedContentRecord = BuildCommittedContentRecord(
            root,
            head.StandardOutput.Trim(),
            contentRecordLines);
        Encoding.UTF8.GetByteCount(committedContentRecord).Should().Be(freeze.ContentRecordBytes);
        Sha256(committedContentRecord).Should().Be(
            freeze.ContentRecordSha256,
            "the committed checkpoint must preserve the active freeze's scoped content anchor");
    }

    private static void ValidateActiveFreezeContentRecordSemantics()
    {
        var ownedBytes = Encoding.UTF8.GetBytes("owned");
        var fixtureBytes = Encoding.UTF8.GetBytes("fixture");
        HistoricalContentRecordRow[] baseline =
        [
            new(" M", "docs/owned.md", ownedBytes.Length, Sha256(ownedBytes)),
            new(" M", ReviewManifestProvenanceFixture, fixtureBytes.Length, Sha256(fixtureBytes))
        ];
        var contentRecord = BuildHistoricalContentRecord(
            baseline.Where(row => row.Path != ReviewManifestProvenanceFixture));
        var includedMutation = BuildHistoricalContentRecord(
            baseline
                .Select(row => row.Path == "docs/owned.md"
                    ? row with { Sha256 = Sha256(Encoding.UTF8.GetBytes("drift")) }
                    : row)
                .Where(row => row.Path != ReviewManifestProvenanceFixture));
        var excludedMutation = BuildHistoricalContentRecord(
            baseline
                .Select(row => row.Path == ReviewManifestProvenanceFixture
                    ? row with { Sha256 = Sha256(Encoding.UTF8.GetBytes("changed")) }
                    : row)
                .Where(row => row.Path != ReviewManifestProvenanceFixture));

        includedMutation.Should().NotBe(
            contentRecord,
            "drift in every non-self-referential target file must invalidate the active content record");
        excludedMutation.Should().Be(
            contentRecord,
            "the sole excluded fixture may change only because it stores the content record itself");
    }

    private static void ValidateActiveFreezeContentRecordBuilders(string root)
    {
        const string probePath = "CLAUDE.md";
        var manifestLine = $" M {probePath}";
        var worktreeBytes = File.ReadAllBytes(Path.Combine(root, probePath));
        var expectedWorktreeRecord = BuildHistoricalContentRecord(
        [
            new(" M", probePath, worktreeBytes.Length, Sha256(worktreeBytes))
        ]);
        BuildWorktreeContentRecord(root, [manifestLine]).Should().Be(
            expectedWorktreeRecord,
            "the active-freeze worktree builder must read and render the declared file bytes");

        var head = RunGit(root, "rev-parse", "HEAD");
        head.ExitCode.Should().Be(0);
        var commit = head.StandardOutput.Trim();
        var committedBytes = ReadGitBlob(root, commit, probePath);
        var expectedCommittedRecord = BuildHistoricalContentRecord(
        [
            new(" M", probePath, committedBytes.Length, Sha256(committedBytes))
        ]);
        BuildCommittedContentRecord(root, commit, [manifestLine]).Should().Be(
            expectedCommittedRecord,
            "the active-freeze committed builder must read and render the declared Git blob bytes");
    }

    private static void ValidateCommitRealFreezeProjection(string root)
    {
        var syntheticStatus = new[]
        {
            " M real-change.md",
            " M index-only-phantom.md",
            "?? new-file.md"
        };
        ProjectCommitRealFreezeManifest(
                syntheticStatus,
                new HashSet<string>(
                    ["real-change.md", "new-file.md"],
                    StringComparer.Ordinal))
            .Should()
            .Equal(
                [" M real-change.md", "?? new-file.md"],
                "status-only entries whose bytes equal HEAD must never enter a frozen manifest");

        var projection = ReadCurrentCommitRealFreezeManifest(root);
        var tracked = RunGit(root, "diff", "--name-only", "--no-renames", "HEAD");
        tracked.ExitCode.Should().Be(0);
        var untracked = RunGit(root, "ls-files", "--others", "--exclude-standard");
        untracked.ExitCode.Should().Be(0);
        var commitRealPaths = NormalizeLineEndings(tracked.StandardOutput)
            .Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Concat(NormalizeLineEndings(untracked.StandardOutput)
                .Split('\n', StringSplitOptions.RemoveEmptyEntries))
            .ToHashSet(StringComparer.Ordinal);
        projection.Select(ReviewManifestPath)
            .Order(StringComparer.Ordinal)
            .Should()
            .Equal(
                commitRealPaths.Order(StringComparer.Ordinal),
                "the review freeze entry set must equal tracked content diffs plus untracked files");
    }

    private static string[] ReadCurrentCommitRealFreezeManifest(string root)
    {
        var status = RunGit(
            root,
            "status",
            "--porcelain=v1",
            "--untracked-files=all",
            "--no-renames");
        status.ExitCode.Should().Be(0);
        var statusLines = NormalizeLineEndings(status.StandardOutput)
            .Split('\n', StringSplitOptions.RemoveEmptyEntries);
        var tracked = RunGit(root, "diff", "--name-only", "--no-renames", "HEAD");
        tracked.ExitCode.Should().Be(0);
        var untracked = RunGit(root, "ls-files", "--others", "--exclude-standard");
        untracked.ExitCode.Should().Be(0);
        var commitRealPaths = NormalizeLineEndings(tracked.StandardOutput)
            .Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Concat(NormalizeLineEndings(untracked.StandardOutput)
                .Split('\n', StringSplitOptions.RemoveEmptyEntries))
            .ToHashSet(StringComparer.Ordinal);

        return ProjectCommitRealFreezeManifest(statusLines, commitRealPaths);
    }

    private static string[] ProjectCommitRealFreezeManifest(
        IEnumerable<string> statusLines,
        IReadOnlySet<string> commitRealPaths) =>
        statusLines
            .Where(line => commitRealPaths.Contains(ReviewManifestPath(line)))
            .ToArray();

    private static void ValidateReviewVerdictEvidence(
        string root,
        ReviewManifestProvenanceEntry entry)
    {
        var reviewRoot = Path.Combine(root, "docs", "review");
        var discoveredPaths = Directory
            .EnumerateFiles(
                reviewRoot,
                $"harmonize-downstream-capability-specs-task-{entry.Task.Replace('.', '-')}*verdict-*.md",
                SearchOption.TopDirectoryOnly)
            .Select(path => RelativePath(root, path))
            .Order(StringComparer.Ordinal)
            .ToArray();
        entry.VerdictEvidence
            .Select(evidence => evidence.Path)
            .Order(StringComparer.Ordinal)
            .Should()
            .Equal(
                discoveredPaths,
                $"Task {entry.Task} must register every immutable verdict without overwriting rejection history");

        foreach (var evidence in entry.VerdictEvidence)
        {
            evidence.Verdict.Should().BeOneOf("APPROVE", "REJECT");
            var verdictPath = Path.Combine(
                root,
                evidence.Path.Replace('/', Path.DirectorySeparatorChar));
            File.Exists(verdictPath).Should().BeTrue("recorded review evidence must exist");
            var verdictBytes = File.ReadAllBytes(verdictPath);
            Sha256(verdictBytes).Should().Be(
                evidence.Sha256,
                "immutable review evidence must remain byte-exact");
            var matches = Regex.Matches(
                NormalizeLineEndings(Encoding.UTF8.GetString(verdictBytes)),
                @"(?mi)^\*\*Verdict(?::\*\*|:)[ \t]*(?:\*\*)?(APPROVE|REJECT)(?:\*\*)?[ \t]*$",
                RegexOptions.CultureInvariant);
            matches.Should().ContainSingle("every verdict file must carry exactly one terminal verdict");
            matches[0].Groups[1].Value.Should().Be(evidence.Verdict);
        }
    }

    private static void ValidateReviewStateEvidence(
        string root,
        ReviewManifestProvenanceEntry entry)
    {
        var approvals = entry.VerdictEvidence.Count(evidence => evidence.Verdict == "APPROVE");
        var rejections = entry.VerdictEvidence.Count(evidence => evidence.Verdict == "REJECT");
        ReviewVerdictEvidence? stateEvidence = null;
        if (entry.StateEvidencePath is not null)
        {
            var matches = entry.VerdictEvidence
                .Where(evidence => evidence.Path == entry.StateEvidencePath)
                .ToArray();
            matches.Should().ContainSingle(
                "the state-evidence path must resolve to exactly one registered immutable verdict");
            stateEvidence = matches.Single();
        }

        switch (entry.ReviewState)
        {
            case MissingApprovalReviewState:
                entry.VerdictEvidence.Should().BeEmpty();
                entry.StateEvidencePath.Should().BeNull();
                RequireMissingApprovalCheckpointAbsent(
                    entry.Task,
                    entry.CheckpointCommit,
                    entry.CheckpointTree);
                break;
            case RejectedReviewState:
                approvals.Should().Be(0);
                rejections.Should().BeGreaterThan(0);
                stateEvidence.Should().NotBeNull();
                stateEvidence!.Verdict.Should().Be("REJECT");
                break;
            case ApprovalAwaitingEvidenceCommitReviewState:
                approvals.Should().BeGreaterThan(0,
                    "first-pass approval and later approved remediation rounds need no prior rejection");
                entry.ApprovalEvidenceCommit.Should().BeNull();
                stateEvidence.Should().NotBeNull();
                stateEvidence!.Verdict.Should().Be("APPROVE");
                RequireIndependentReviewAuthority(entry.Task, stateEvidence.Path);
                break;
            case ApprovedReviewState:
                approvals.Should().BeGreaterThan(0,
                    "an approved task may retain more than one immutable approval round");
                stateEvidence.Should().NotBeNull();
                stateEvidence!.Verdict.Should().Be("APPROVE");
                RequireIndependentReviewAuthority(entry.Task, stateEvidence.Path);
                ValidateCommittedApprovalEvidence(
                    root,
                    entry,
                    stateEvidence,
                    requireReviewedTargetAsDirectParent: true);
                break;
            case OwnerAuthorizationAwaitingEvidenceCommitReviewState:
                RequireRetroactiveOwnerAuthorizationTask(entry.Task);
                approvals.Should().Be(1);
                entry.ApprovalEvidenceCommit.Should().BeNull();
                entry.CheckpointCommit.Should().NotBeNullOrWhiteSpace();
                entry.CheckpointTree.Should().NotBeNullOrWhiteSpace();
                stateEvidence.Should().NotBeNull();
                stateEvidence!.Verdict.Should().Be("APPROVE");
                RequireOwnerAuthorizationAuthority(entry.Task, stateEvidence.Path);
                break;
            case OwnerAuthorizedReviewState:
                RequireRetroactiveOwnerAuthorizationTask(entry.Task);
                approvals.Should().Be(1);
                entry.CheckpointCommit.Should().NotBeNullOrWhiteSpace();
                entry.CheckpointTree.Should().NotBeNullOrWhiteSpace();
                stateEvidence.Should().NotBeNull();
                stateEvidence!.Verdict.Should().Be("APPROVE");
                RequireOwnerAuthorizationAuthority(entry.Task, stateEvidence.Path);
                ValidateCommittedApprovalEvidence(
                    root,
                    entry,
                    stateEvidence,
                    requireReviewedTargetAsDirectParent: false);
                break;
            default:
                throw new InvalidDataException(
                    $"Unsupported review state '{entry.ReviewState}' for Task {entry.Task}.");
        }
    }

    private static void ValidateCommittedApprovalEvidence(
        string root,
        ReviewManifestProvenanceEntry entry,
        ReviewVerdictEvidence stateEvidence,
        bool requireReviewedTargetAsDirectParent)
    {
        entry.ApprovalEvidenceCommit.Should().NotBeNullOrWhiteSpace(
            "approved states must name the distinct commit that preserved their approval evidence");

        var commit = RunGit(
            root,
            "rev-parse",
            "--verify",
            $"{entry.ApprovalEvidenceCommit}^{{commit}}");
        commit.ExitCode.Should().Be(
            0,
            $"Task {entry.Task} approval-evidence commit must resolve: {commit.StandardError}");
        NormalizeLineEndings(commit.StandardOutput).Trim().Should().Be(
            entry.ApprovalEvidenceCommit,
            "approval-evidence commits must use the exact full object id rather than an ambiguous prefix");

        entry.ReviewedTargetCommit.Should().NotBeNullOrWhiteSpace(
            "approved states must name the exact reviewed target that directly precedes their evidence commit");
        var commitLine = RunGit(
            root,
            "rev-list",
            "--parents",
            "-n",
            "1",
            entry.ApprovalEvidenceCommit!);
        commitLine.ExitCode.Should().Be(
            0,
            $"Task {entry.Task} approval-evidence parent must resolve: {commitLine.StandardError}");
        var commitAndParents = NormalizeLineEndings(commitLine.StandardOutput)
            .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        commitAndParents.Should().HaveCount(
            2,
            $"Task {entry.Task} approval evidence must be one distinct non-merge commit directly after the reviewed target");
        commitAndParents[0].Should().Be(
            entry.ApprovalEvidenceCommit,
            $"Task {entry.Task} approval evidence must resolve to its registered commit");
        if (requireReviewedTargetAsDirectParent)
        {
            commitAndParents[1].Should().Be(
                entry.ReviewedTargetCommit,
                $"Task {entry.Task} independent approval-evidence commit parent must be the exact reviewed target");
        }
        else
        {
            var targetAncestry = RunGit(
                root,
                "merge-base",
                "--is-ancestor",
                entry.ReviewedTargetCommit!,
                entry.ApprovalEvidenceCommit!);
            targetAncestry.ExitCode.Should().Be(
                0,
                $"Task {entry.Task} retroactively recorded owner authorization must still descend from its exact reviewed target");
        }

        var ancestry = RunGit(
            root,
            "merge-base",
            "--is-ancestor",
            entry.ApprovalEvidenceCommit!,
            "HEAD");
        ancestry.ExitCode.Should().Be(
            0,
            $"Task {entry.Task} approval evidence must remain in the current checkpoint lineage");

        var committedVerdict = RunGit(
            root,
            "show",
            $"{entry.ApprovalEvidenceCommit}:{stateEvidence.Path}");
        committedVerdict.ExitCode.Should().Be(
            0,
            $"Task {entry.Task} approval-evidence commit must contain {stateEvidence.Path}");
        NormalizeLineEndings(committedVerdict.StandardOutput).Should().Be(
            NormalizeLineEndings(File.ReadAllText(Path.Combine(
                root,
                stateEvidence.Path.Replace('/', Path.DirectorySeparatorChar)))),
            "the evidence commit must preserve the registered governing verdict byte content");

        var verdictAddition = RunGit(
            root,
            "diff-tree",
            "--root",
            "--no-commit-id",
            "--name-status",
            "-r",
            "--no-renames",
            entry.ApprovalEvidenceCommit!,
            "--",
            stateEvidence.Path);
        verdictAddition.ExitCode.Should().Be(
            0,
            $"Task {entry.Task} approval-evidence addition must resolve: {verdictAddition.StandardError}");
        NormalizeLineEndings(verdictAddition.StandardOutput).Trim().Should().Be(
            $"A\t{stateEvidence.Path}",
            "the approval-evidence commit must add the governing verdict rather than merely contain it");
    }

    private static void RequireIndependentReviewAuthority(string owner, string evidencePath)
    {
        if (evidencePath.Contains("-owner-approval-verdict-", StringComparison.Ordinal))
        {
            throw new InvalidDataException(
                $"Independent review state {owner} cannot use owner-approval evidence {evidencePath}.");
        }
    }

    private static void RequireOwnerAuthorizationAuthority(string owner, string evidencePath)
    {
        if (!evidencePath.Contains("-owner-approval-verdict-", StringComparison.Ordinal))
        {
            throw new InvalidDataException(
                $"Owner-authorized state {owner} must use an owner-approval verdict, found {evidencePath}.");
        }
    }

    private static void RequireRetroactiveOwnerAuthorizationTask(string task)
    {
        if (!string.Equals(task, RetroactiveOwnerAuthorizationTask, StringComparison.Ordinal))
        {
            throw new InvalidDataException(
                $"Only historical Task {RetroactiveOwnerAuthorizationTask} may use the retroactive owner-authorization lineage rule, found Task {task}.");
        }
    }

    private static void ValidateReviewAuthoritySemantics()
    {
        RequireIndependentReviewAuthority("synthetic-independent", "docs/review/independent-review-verdict.md");
        RequireOwnerAuthorizationAuthority(
            RetroactiveOwnerAuthorizationTask,
            "docs/review/synthetic-owner-approval-verdict-2026-08-31.md");
        RequireRetroactiveOwnerAuthorizationTask(RetroactiveOwnerAuthorizationTask);

        Action ownerEvidenceAsIndependent = () => RequireIndependentReviewAuthority(
            "synthetic-independent",
            "docs/review/synthetic-owner-approval-verdict-2026-08-31.md");
        ownerEvidenceAsIndependent.Should().Throw<InvalidDataException>()
            .WithMessage("*Independent review state*owner-approval evidence*");

        Action independentEvidenceAsOwner = () => RequireOwnerAuthorizationAuthority(
            "synthetic-owner",
            "docs/review/independent-review-verdict.md");
        independentEvidenceAsOwner.Should().Throw<InvalidDataException>()
            .WithMessage("*Owner-authorized state*owner-approval verdict*");

        Action unrelatedOwnerAuthorization = () => RequireRetroactiveOwnerAuthorizationTask("7.4");
        unrelatedOwnerAuthorization.Should().Throw<InvalidDataException>()
            .WithMessage("*Only historical Task 5.3*found Task 7.4*");
    }

    private static void ValidateMissingApprovalStateSemantics()
    {
        Action invalidCommit = () => RequireMissingApprovalCheckpointAbsent(
            "synthetic-commit",
            SyntheticGitObjectId,
            null);
        Action invalidTree = () => RequireMissingApprovalCheckpointAbsent(
            "synthetic-tree",
            null,
            SyntheticGitObjectId);

        invalidCommit.Should().Throw<InvalidDataException>().WithMessage("*synthetic-commit*checkpoint*");
        invalidTree.Should().Throw<InvalidDataException>().WithMessage("*synthetic-tree*checkpoint*");
        RequireMissingApprovalCheckpointAbsent("synthetic-clean", null, null);
    }

    private static void RequireMissingApprovalCheckpointAbsent(
        string task,
        string? checkpointCommit,
        string? checkpointTree)
    {
        if (checkpointCommit is not null || checkpointTree is not null)
        {
            throw new InvalidDataException(
                $"Task {task} cannot record a checkpoint while review state is MissingApproval; " +
                "use independent approval or an explicit owner-authorization state.");
        }
    }

    private static HashSet<string> ReadNormalizedReviewManifestPaths(string root, string relativePath)
    {
        var path = Path.Combine(root, relativePath.Replace('/', Path.DirectorySeparatorChar));
        File.Exists(path).Should().BeTrue("the active review manifest must exist");
        var bytes = File.ReadAllBytes(path);
        (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
            .Should()
            .BeFalse("review manifests use UTF-8 without BOM");
        var text = NormalizeLineEndings(Encoding.UTF8.GetString(bytes));
        text.Should().EndWith("\n");
        return text[..^1]
            .Split('\n')
            .Select(ReviewManifestPath)
            .ToHashSet(StringComparer.Ordinal);
    }

    private static ReviewManifest ReadReviewManifest(string root, string relativePath)
    {
        var path = Path.Combine(root, relativePath.Replace('/', Path.DirectorySeparatorChar));
        File.Exists(path).Should().BeTrue("the recorded review manifest must exist");
        var bytes = File.ReadAllBytes(path);
        (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
            .Should()
            .BeFalse("review manifests use UTF-8 without BOM");
        var text = Encoding.UTF8.GetString(bytes);
        text.Should().NotContain("\r");
        text.Should().EndWith("\n");
        var lines = text[..^1].Split('\n');
        return new ReviewManifest(bytes, lines);
    }

    private static string[] ReadCommittedPaths(
        string root,
        string baseCommit,
        string checkpointCommit)
    {
        var diff = RunGit(
            root,
            "diff",
            "--name-only",
            $"{baseCommit}..{checkpointCommit}");
        diff.ExitCode.Should().Be(0);
        return NormalizeLineEndings(diff.StandardOutput)
            .Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Order(StringComparer.Ordinal)
            .ToArray();
    }

    private static string BuildCommittedContentRecord(
        string root,
        string commit,
        IEnumerable<string> manifestLines) =>
        string.Join(
            '\n',
            manifestLines
                .Select(line =>
                {
                    var path = ReviewManifestPath(line);
                    var bytes = ReadGitBlob(root, commit, path);
                    return $"{line[..2]}\t{path}\t{bytes.Length}\t{Sha256(bytes)}";
                })
                .Order(StringComparer.Ordinal)) + "\n";

    private static string BuildWorktreeContentRecord(
        string root,
        IEnumerable<string> manifestLines) =>
        string.Join(
            '\n',
            manifestLines
                .Select(line =>
                {
                    var path = ReviewManifestPath(line);
                    var bytes = File.ReadAllBytes(Path.Combine(
                        root,
                        path.Replace('/', Path.DirectorySeparatorChar)));
                    return $"{line[..2]}\t{path}\t{bytes.Length}\t{Sha256(bytes)}";
                })
                .Order(StringComparer.Ordinal)) + "\n";

    private static string BuildHistoricalContentRecord(
        IEnumerable<HistoricalContentRecordRow> rows) =>
        string.Join(
            '\n',
            rows
                .Select(row => $"{row.Status}\t{row.Path}\t{row.Bytes}\t{row.Sha256}")
                .Order(StringComparer.Ordinal)) + "\n";

    private static byte[] ReadGitBlob(
        string root,
        string commit,
        string relativePath)
    {
        var startInfo = new ProcessStartInfo("git")
        {
            WorkingDirectory = root,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        startInfo.ArgumentList.Add("cat-file");
        startInfo.ArgumentList.Add("blob");
        startInfo.ArgumentList.Add($"{commit}:{relativePath}");

        using var process = Process.Start(startInfo) ??
            throw new InvalidOperationException("Unable to start git for review content validation.");
        var standardError = process.StandardError.ReadToEndAsync();
        using var output = new MemoryStream();
        process.StandardOutput.BaseStream.CopyTo(output);
        process.WaitForExit();
        if (process.ExitCode != 0)
        {
            throw new InvalidDataException(
                $"Unable to read '{relativePath}' from checkpoint {commit}: " +
                standardError.GetAwaiter().GetResult());
        }

        return output.ToArray();
    }

    private static string ReviewManifestPath(string line)
    {
        if (line.Length < 4 || line[2] != ' ')
        {
            throw new InvalidDataException($"Invalid review manifest record '{line}'.");
        }

        return line[3..];
    }

    private static Match[] ReadCiWorkflowSteps(string workflow) =>
        Regex.Matches(
            workflow,
            @"(?ms)^[ \t]*-[ \t]+(?:name|uses):[^\n]*(?:\n.*?)(?=^[ \t]*-[ \t]+(?:name|uses):|\z)",
            RegexOptions.CultureInvariant)
        .Cast<Match>()
        .ToArray();

    private static bool IsGeneratedBuildPath(string path) =>
        path.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            .Any(segment =>
                segment.Equals("bin", StringComparison.OrdinalIgnoreCase) ||
                segment.Equals("obj", StringComparison.OrdinalIgnoreCase));

    private static void RequireMarkdownLinkTarget(
        string repositoryRoot,
        string sourceDocumentPath,
        string block,
        string label,
        string expectedRelativePath,
        string? expectedAnchor,
        string? expectedHeading)
    {
        var matches = Regex.Matches(
            block,
            $@"\[{Regex.Escape(label)}\]\((?<target>[^)]+)\)",
            RegexOptions.CultureInvariant);
        matches.Should().ContainSingle("the normative companion link {0} must occur exactly once", label);

        var expectedTarget = expectedAnchor is null
            ? expectedRelativePath
            : $"{expectedRelativePath}#{expectedAnchor}";
        matches[0].Groups["target"].Value.Should().Be(
            expectedTarget,
            "the normative companion link {0} must continue to address its approved target",
            label);

        var sourcePath = Path.Combine(
            repositoryRoot,
            sourceDocumentPath.Replace('/', Path.DirectorySeparatorChar));
        var targetPath = Path.GetFullPath(Path.Combine(
            Path.GetDirectoryName(sourcePath)!,
            expectedRelativePath.Replace('/', Path.DirectorySeparatorChar)));
        File.Exists(targetPath).Should().BeTrue(
            "the normative companion link {0} must resolve to an existing document",
            label);
        if (expectedHeading is not null)
        {
            var target = NormalizeLineEndings(OpenSpec24History.ReadAllText(targetPath));
            target.Should().Contain(
                expectedHeading,
                "the normative companion anchor {0} must resolve to its approved heading",
                expectedAnchor);
        }
    }

    private static string NormalizeCiWorkflowStep(Match step) =>
        Regex.Replace(step.Value, @"\s+", " ");

    private static void ValidateInfrastructureGuardCiLane(string root)
    {
        var workflowPath = Path.Combine(root, ".github", "workflows", "ci.yml");
        var workflow = NormalizeLineEndings(File.ReadAllText(workflowPath));
        var workflowSteps = ReadCiWorkflowSteps(workflow);
        var checkoutSteps = workflowSteps
            .Where(step => Regex.IsMatch(
                step.Value,
                @"(?m)^[ \t]*(?:-[ \t]+)?uses:[ \t]+actions/checkout@[^ \t\r\n]+[ \t]*$",
                RegexOptions.CultureInvariant))
            .ToArray();
        checkoutSteps.Should().NotBeEmpty("CI must check out repository source before running validation");
        checkoutSteps.Should().OnlyContain(
            step => Regex.IsMatch(
                step.Value,
                @"(?m)^[ \t]+fetch-depth:[ \t]+0[ \t]*$",
                RegexOptions.CultureInvariant),
            "every CI checkout must retain full history so available historical corroboration cannot silently degrade to an object-missing skip");

        var guardSteps = Regex.Matches(
            workflow,
            @"(?ms)^[ \t]*-[ \t]+name:[ \t]+Infrastructure contract guards[ \t]*$.*?(?=^[ \t]*-[ \t]+(?:name|uses):|\z)",
            RegexOptions.CultureInvariant);
        guardSteps.Should().ContainSingle(
            "CI must execute the must-be-green infrastructure guard disposition exactly once");
        var normalizedCommand = NormalizeCiWorkflowStep(guardSteps[0]);
        normalizedCommand.Should().Contain(
            "dotnet test tests/OrcaCore.DeveloperSurface.Guards/OrcaCore.DeveloperSurface.Guards.csproj");
        normalizedCommand.Should().Contain("--no-build --no-restore -c Release");
        normalizedCommand.Should().Contain("--filter \"Disposition=Infrastructure\"");
    }

    private static void ValidateReviewArtifact(
        string root,
        IReadOnlyCollection<ProvenanceRow> rows,
        OpenSpecProvenanceCheckpoint checkpoint)
    {
        SupersededOpenSpecProvenanceArtifacts.Should().HaveCount(
            SupersededOpenSpecProvenanceArtifactCatalogCount);
        var supersededArtifactCatalog = string.Join(
            '\n',
            SupersededOpenSpecProvenanceArtifacts
                .Select(artifact => $"{artifact.Path}\t{artifact.NormalizedSha256}")
                .Order(StringComparer.Ordinal)) + "\n";
        Sha256(supersededArtifactCatalog).Should().Be(
            SupersededOpenSpecProvenanceArtifactCatalogSha256,
            "superseded provenance artifacts must remain permanently pinned by guard source");
        foreach (var artifact in SupersededOpenSpecProvenanceArtifacts)
        {
            artifact.Path.Should().NotBe(
                checkpoint.ArtifactPath,
                "the current provenance artifact must not also be catalogued as superseded");
            var supersededPath = Path.Combine(
                root,
                artifact.Path.Replace('/', Path.DirectorySeparatorChar));
            File.Exists(supersededPath).Should().BeTrue(
                $"superseded provenance artifact {artifact.Path} must remain available");
            Sha256(NormalizeLineEndings(File.ReadAllText(supersededPath))).Should().Be(
                artifact.NormalizedSha256,
                $"superseded provenance artifact {artifact.Path} must retain its reviewed bytes");
        }

        var openSpecChangesPath = Path.Combine(
            root,
            OpenSpecChangesRoot.Replace('/', Path.DirectorySeparatorChar));
        var discoveredProvenanceArtifacts = Directory
            .EnumerateFiles(openSpecChangesPath, "*.md", SearchOption.AllDirectories)
            .Where(path => Path.GetFileName(path).Contains(
                OpenSpecProvenanceArtifactNameFragment,
                StringComparison.Ordinal))
            .Select(path => RelativePath(root, path))
            .Order(StringComparer.Ordinal)
            .ToArray();
        var governedProvenanceArtifacts = SupersededOpenSpecProvenanceArtifacts
            .Select(artifact => artifact.Path)
            .Append(checkpoint.ArtifactPath)
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToArray();
        discoveredProvenanceArtifacts.Should().Equal(
            governedProvenanceArtifacts,
            "every OpenSpec provenance artifact must be the current record or a permanently catalogued predecessor");

        var artifactPath = Path.Combine(
            root,
            checkpoint.ArtifactPath.Replace('/', Path.DirectorySeparatorChar));
        File.Exists(artifactPath).Should().BeTrue("the reviewed provenance artifact must exist");
        var normalizedArtifact = NormalizeLineEndings(File.ReadAllText(artifactPath));
        checkpoint.ArtifactNormalizedSha256.Should().Be(
            CurrentOpenSpecProvenanceSha256,
            "the current human record must not be self-attesting through fixture edits");
        var pendingCount = rows.Count(row => row.State is
            ProvenanceState.PendingAddition or
            ProvenanceState.PendingAddedCanonicalConflict or
            ProvenanceState.PendingModification or
            ProvenanceState.PendingRemoval);
        RequireArtifactClaim(normalizedArtifact, $"- record rows: {checkpoint.RecordCount}");
        RequireArtifactClaim(
            normalizedArtifact,
            $"- record bytes: {FormatCount(checkpoint.RecordBytes)}");
        RequireArtifactClaim(
            normalizedArtifact,
            $"- record SHA-256: `{checkpoint.RecordSha256}`");
        RequireArtifactClaim(
            normalizedArtifact,
            $"- synchronized operations: {rows.Count(row => row.State == ProvenanceState.Synchronized)}");
        RequireArtifactClaim(
            normalizedArtifact,
            $"- pending canonical operations: {pendingCount}");
        RequireArtifactClaim(
            normalizedArtifact,
            "- declared new-capability requirements outside the canonical set: " +
            rows.Count(row => row.State == ProvenanceState.NewCapabilityOutsideCanonical));
        RequireArtifactClaim(
            normalizedArtifact,
            $"- semantic approval eligible: {(checkpoint.SemanticApprovalEligible ? "yes" : "no")}");
        foreach (var state in Enum.GetValues<ProvenanceState>())
        {
            RequireArtifactClaim(
                normalizedArtifact,
                $"| `{state}` | {rows.Count(row => row.State == state)} |");
        }

        RequireArtifactClaim(
            normalizedArtifact,
            $"- canonical capability directories: {checkpoint.CanonicalCapabilityCount}");
        RequireArtifactClaim(
            normalizedArtifact,
            $"- record bytes: {FormatCount(checkpoint.CanonicalCapabilityBytes)}");
        RequireArtifactClaim(
            normalizedArtifact,
            $"- SHA-256: `{checkpoint.CanonicalCapabilitySha256}`");
        RequireArtifactClaim(
            normalizedArtifact,
            $"- capability directories: {checkpoint.CapabilityDirectoryCount}");
        RequireArtifactClaim(
            normalizedArtifact,
            $"- record bytes: {FormatCount(checkpoint.CapabilityDirectoryBytes)}");
        RequireArtifactClaim(
            normalizedArtifact,
            $"- SHA-256: `{checkpoint.CapabilityDirectorySha256}`");
        foreach (var operation in checkpoint.PendingCanonicalOperations)
        {
            RequireArtifactClaim(
                normalizedArtifact,
                $"| `{operation.Capability}` | {operation.Count} | " +
                $"{operation.TurnsGreenChange} task {operation.TurnsGreenTask} |");
        }

        Sha256(normalizedArtifact).Should().Be(
            checkpoint.ArtifactNormalizedSha256,
            "the human-readable provenance artifact must remain byte-accountable after LF normalization");
    }

    private static void RequireArtifactClaim(string artifact, string claim) =>
        artifact.Should().Contain(
            claim,
            "the human-readable provenance artifact must agree with live executable evidence");

    private static bool ContainsIdentifierToken(string text, string identifier) =>
        Regex.IsMatch(
            text,
            @"(?<![\p{L}\p{Nd}_])" + Regex.Escape(identifier) + @"(?![\p{L}\p{Nd}_])",
            RegexOptions.CultureInvariant);

    private static string FormatCount(int value) =>
        value.ToString("N0", CultureInfo.InvariantCulture);

    private static string ReadOpenTaskBlock(string taskLedger, string task)
    {
        var match = Regex.Match(
            taskLedger,
            $@"(?ms)^- \[ \] {Regex.Escape(task)}\b.*?(?=^- \[[ x]\] \d+\.\d+\b|\z)",
            RegexOptions.CultureInvariant);
        if (!match.Success)
        {
            throw new InvalidDataException(
                $"Every unresolved canonical operation must have one open turns-green task '{task}'.");
        }

        return match.Value;
    }

    private static ProvenanceRow ClassifyProvenance(
        IReadOnlyDictionary<string, IReadOnlyDictionary<string, CanonicalRequirement>> canonicalRequirements,
        DeltaRequirement requirement)
    {
        if (!canonicalRequirements.TryGetValue(requirement.Capability, out var capabilityRequirements))
        {
            if (requirement.CapabilityKind != CapabilityKind.New)
            {
                throw new InvalidDataException(
                    $"Modified capability '{requirement.Capability}' has no canonical spec for " +
                    $"'{requirement.Change} :: {requirement.Requirement}'.");
            }

            return CreateProvenanceRow(
                requirement,
                ProvenanceState.NewCapabilityOutsideCanonical,
                canonicalBlock: null);
        }

        var canonicalExists = capabilityRequirements.TryGetValue(
            requirement.Requirement,
            out var canonicalRequirement);
        var canonicalBlock = canonicalRequirement?.Block;
        var blocksMatch = canonicalExists &&
                          string.Equals(requirement.Block, canonicalBlock, StringComparison.Ordinal);
        var state = requirement.Operation switch
        {
            RequirementOperation.Added when !canonicalExists => ProvenanceState.PendingAddition,
            RequirementOperation.Added when blocksMatch => ProvenanceState.Synchronized,
            RequirementOperation.Added => ProvenanceState.PendingAddedCanonicalConflict,
            RequirementOperation.Modified when !canonicalExists => throw new InvalidDataException(
                $"Modified requirement heading '{requirement.Capability} :: {requirement.Requirement}' " +
                $"from '{requirement.Change}' does not match canonical verbatim."),
            RequirementOperation.Modified when blocksMatch => ProvenanceState.Synchronized,
            RequirementOperation.Modified => ProvenanceState.PendingModification,
            RequirementOperation.Removed when canonicalExists => ProvenanceState.PendingRemoval,
            RequirementOperation.Removed => ProvenanceState.Synchronized,
            _ => throw new ArgumentOutOfRangeException(nameof(requirement.Operation))
        };

        return CreateProvenanceRow(requirement, state, canonicalBlock);
    }

    private static IReadOnlyDictionary<string, IReadOnlyDictionary<string, CanonicalRequirement>>
        PriorDagFacadeCanonicalBlocks(string root,
            IReadOnlyDictionary<string, IReadOnlyDictionary<string, CanonicalRequirement>> canonical,
            PostGateAmendmentCheckpoint checkpoint)
    {
        checkpoint.DagFacadeCompleteEvidence.Should().Be(ExactDagFacadeCompleteEvidence);
        var result = canonical.ToDictionary(item => item.Key, item => item.Value, StringComparer.Ordinal);
        foreach (var row in checkpoint.ProposedDagFacadeSeamSuccessors)
        {
            var current = canonical[row.Capability][row.Requirement].Block;
            Sha256(current).Should().BeOneOf(row.ProposedBlockSha256, row.PredecessorBlockSha256);
            var before = ReadResolvedPostGateOwner(root, row.PredecessorChange, row.Capability, row.Requirement).Block;
            Sha256(before).Should().Be(row.PredecessorBlockSha256);
            result[row.Capability] = new Dictionary<string, CanonicalRequirement>(result[row.Capability], StringComparer.Ordinal)
                { [row.Requirement] = new(row.Requirement, before) };
        }
        return result;
    }

    private static ProvenanceRow ClassifyPostGateProvenance(
        string root,
        IReadOnlyDictionary<string, IReadOnlyDictionary<string, CanonicalRequirement>> canonicalRequirements,
        DeltaRequirement requirement,
        PostGateAmendmentCheckpoint checkpoint)
    {
        var facade = checkpoint.ProposedDagFacadeSeamSuccessors.SingleOrDefault(row =>
            row.Capability == requirement.Capability && row.Requirement == requirement.Requirement);
        if (facade is not null && checkpoint.DagFacadeCompleteEvidence is not null &&
            Sha256(canonicalRequirements[facade.Capability][facade.Requirement].Block) == facade.ProposedBlockSha256)
        {
            if (requirement.Change == DagFacadeSeamChange) return ClassifyProvenance(canonicalRequirements, requirement);
            var prior = PriorDagFacadeCanonicalBlocks(root, canonicalRequirements, checkpoint);
            var historical = ClassifyPostGateProvenance(root, prior, requirement, checkpoint);
            historical.State.Should().BeOneOf(ProvenanceState.Synchronized, ProvenanceState.SupersededByApprovedSuccessor);
            return CreateProvenanceRow(requirement, ProvenanceState.SupersededByApprovedSuccessor,
                canonicalRequirements[facade.Capability][facade.Requirement].Block);
        }
        if (requirement.Capability == ShutdownStartReservationCapability &&
            requirement.Requirement == ShutdownStartReservationRequirement &&
            requirement.Change is "add-ephemeral-host-shutdown" or "expose-ephemeral-failures-and-settlement")
        {
            var expected = requirement.Change == "add-ephemeral-host-shutdown"
                ? "009db0deff82740ebecb0d5b92027d576b3686316d8a861493142d3eb8409fc9"
                : "496fe273722960b7365d8ad578ccbd00e11b52ebf442784238f072b20a59b03d";
            Sha256(requirement.Block).Should().Be(expected, "both original owner deltas remain immutable");
            var current = canonicalRequirements[requirement.Capability][requirement.Requirement].Block;
            Sha256(current).Should().Be("af76ed399e86348c0710be62a0bb71222f591e8caed5f0b23a8d7753939fba22");
            return CreateProvenanceRow(requirement, ProvenanceState.SupersededByApprovedSuccessor, current);
        }

        using var issue16 = ReadEphemeralFailureSettlementRegistry(root);
        foreach (var row in issue16.RootElement.GetProperty("proposedSuccessors").EnumerateArray())
        {
            if (requirement.Change != row.GetProperty("predecessorChange").GetString() ||
                requirement.Capability != row.GetProperty("capability").GetString() ||
                requirement.Requirement != row.GetProperty("requirement").GetString()) continue;
            Sha256(requirement.Block).Should().Be(row.GetProperty("predecessorBlockSha256").GetString(),
                "a prepared successor cannot rewrite its approved predecessor");
            var current = canonicalRequirements[requirement.Capability][requirement.Requirement].Block;
            Sha256(current).Should().Be(row.GetProperty("canonicalBlockSha256").GetString());
            return CreateProvenanceRow(requirement, ProvenanceState.SupersededByApprovedSuccessor, current);
        }
        var predecessor = checkpoint.SupersededRuntimeViewPredecessors
            .Concat(checkpoint.SupersededDagRunPredecessors).SingleOrDefault(item =>
            item.Change == requirement.Change && item.Capability == requirement.Capability &&
            item.Requirement == requirement.Requirement);
        if (predecessor is null) return ClassifyProvenance(canonicalRequirements, requirement);
        requirement.Operation.ToString().ToUpperInvariant().Should().Be(predecessor.Operation);
        Sha256(requirement.Block).Should().Be(predecessor.DeltaBlockSha256,
            "an approved successor must never erase or reword its historical predecessor delta");
        var canonicalBlock = canonicalRequirements[requirement.Capability][requirement.Requirement].Block;
        Sha256(canonicalBlock).Should().Be(predecessor.CanonicalBlockSha256,
            "supersession is bound to the newest approved canonical block, not a general drift waiver");
        return CreateProvenanceRow(requirement, ProvenanceState.SupersededByApprovedSuccessor, canonicalBlock);
    }

    private static ProvenanceRow CreateProvenanceRow(
        DeltaRequirement requirement,
        ProvenanceState state,
        string? canonicalBlock)
    {
        var canonicalHash = canonicalBlock is null ? "-" : Sha256(canonicalBlock);
        var line = string.Join('\t',
            requirement.Change,
            requirement.Capability,
            requirement.CapabilityKind.ToString().ToUpperInvariant(),
            requirement.Operation.ToString().ToUpperInvariant(),
            requirement.Requirement,
            state.ToString(),
            Sha256(requirement.Block),
            canonicalHash);
        return new ProvenanceRow(requirement, state, line);
    }

    private static void RequireSemanticApproval(IReadOnlyCollection<ProvenanceRow> pending)
    {
        if (pending.Count == 0)
        {
            return;
        }

        var summary = pending
            .GroupBy(row => row.Requirement.Capability, StringComparer.Ordinal)
            .OrderBy(group => group.Key, StringComparer.Ordinal)
            .Select(group => $"{group.Key}={group.Count()}");
        throw new InvalidDataException(
            $"Checkpoint provenance has {pending.Count} unresolved change-to-canonical operation(s): " +
            $"{string.Join(", ", summary)}. Structural OpenSpec validation is not semantic approval.");
    }

    private static string Sha256(string content) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(content))).ToLowerInvariant();

    private static string Sha256(byte[] content) =>
        Convert.ToHexString(SHA256.HashData(content)).ToLowerInvariant();

    private static string NormalizeLineEndings(string content) =>
        content.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');

    private static string GetDirectoryName(string path) =>
        Path.GetFileName(path) ??
        throw new InvalidDataException($"Path '{path}' has no directory name.");

    private static string RelativePath(string root, string path) =>
        Path.GetRelativePath(root, path).Replace('\\', '/');

    private enum CapabilityKind
    {
        New,
        Modified
    }

    private enum RequirementOperation
    {
        Added,
        Modified,
        Removed
    }

    private enum ProvenanceState
    {
        Synchronized,
        SupersededByApprovedSuccessor,
        SupersededByOwnerAuthorizedCandidate,
        PendingAddition,
        PendingAddedCanonicalConflict,
        PendingModification,
        PendingRemoval,
        NewCapabilityOutsideCanonical
    }

    private sealed record ImmutableDocumentHistoryFixture(
        int SchemaVersion,
        string RecordFormat,
        string Normalization,
        string BaselineCommit,
        int BaselineCount,
        int BaselineBytes,
        string BaselineSha256,
        MutableHistoricalDocumentPath[] MutablePaths,
        string ActiveFreezeManifestPath,
        ImmutableHistoricalDocumentRecord[] Records,
        ImmutableHistoricalDocumentRecord[] AppendOnlyRecords);

    private sealed record MutableHistoricalDocumentPath(string Path, string Purpose);

    private sealed record ImmutableHistoricalDocumentRecord(string Path, int Bytes, string Sha256);
    private sealed record DeclaredCapability(string Name, CapabilityKind Kind);

    private sealed record RequirementBlock(
        string Requirement,
        RequirementOperation? Operation,
        string Block);

    private sealed record CanonicalRequirement(string Requirement, string Block);
    private sealed record PostGateDagFacadeCompleteEvidence(string Stage, string ImplementationCheckpoint,
        string ImplementationEvidenceCommit, string MergeCheckpoint, string MergeEvidenceCommit,
        string OwnerDirectionPath, string OwnerDirectionSha256);

    private sealed record DeltaRequirement(
        string Change,
        string Capability,
        CapabilityKind CapabilityKind,
        string Requirement,
        RequirementOperation Operation,
        string Block);

    private sealed record ProvenanceRow(
        DeltaRequirement Requirement,
        ProvenanceState State,
        string RecordLine);

    private sealed record ProvenanceCapabilityCount(string Capability, int Count);

    private sealed record OpenSpecProvenanceCheckpoint(
        int SchemaVersion,
        string RecordFormat,
        int RecordCount,
        int RecordBytes,
        string RecordSha256,
        bool SemanticApprovalEligible,
        ProvenancePendingCapability[] PendingCanonicalOperations,
        ProvenanceNewCapability[] ActiveNewCapabilitiesOutsideCanonical,
        ProvenanceNewCanonicalCapability[] ActiveNewCapabilitiesAlreadyCanonical,
        string HistoricalCanonicalSourceCommit,
        string HistoricalCanonicalRemovalCatalogSha256,
        HistoricalCanonicalRemoval[] HistoricalCanonicalRemovals,
        string CanonicalCapabilityRecordFormat,
        int CanonicalCapabilityCount,
        int CanonicalCapabilityBytes,
        string CanonicalCapabilitySha256,
        string CanonicalPreambleRecordFormat,
        int CanonicalPreambleCount,
        int CanonicalPreambleBytes,
        string CanonicalPreambleSha256,
        CanonicalPreambleHash[] CanonicalPreambles,
        string CapabilityDirectoryRecordFormat,
        int CapabilityDirectoryCount,
        int CapabilityDirectoryBytes,
        string CapabilityDirectorySha256,
        string ArtifactPath,
        string ArtifactNormalizedSha256);

    private sealed record CanonicalPreambleHash(
        string Capability,
        string NormalizedSha256);

    private sealed record ProvenancePendingCapability(
        string Capability,
        int Count,
        string TurnsGreenChange,
        string TurnsGreenTask);

    private sealed record ProvenanceNewCapability(
        string Capability,
        int Count,
        string Disposition,
        string Evidence);

    private sealed record ProvenanceDeclaredNewCapability(
        string Change,
        string Capability,
        int Count);

    private sealed record ProvenanceNewCanonicalCapability(
        string Change,
        string Capability,
        int Count,
        string Disposition,
        string PostGateAmendmentId,
        string Evidence);

    private sealed record PostGateAmendmentCheckpoint(
        int SchemaVersion,
        string[] RequiredStages,
        PostGateProposedSuccessor[] ProposedRequirementSuccessors,
        PostGateApprovedPendingEvidence ApprovedPendingEvidence,
        PostGateApprovedPendingSuccessor[] ApprovedPendingRequirementSuccessors,
        PostGateCompleteEvidence CompleteEvidence,
        PostGateRuntimeViewSuccessor[] ProposedRuntimeViewSuccessors,
        PostGateApprovedPendingEvidence ApprovedRuntimeViewEvidence,
        PostGateApprovedPendingSuccessor[] ApprovedRuntimeViewRequirementSuccessors,
        PostGateSupersededPredecessor[] SupersededRuntimeViewPredecessors,
        PostGateHistoricalArtifact[] HistoricalRuntimeViewContractArtifacts,
        PostGateCompleteEvidence RuntimeViewCompleteEvidence,
        string RuntimeViewActivationCommit,
        PostGateProposedRunSuccessor[] ProposedDagRunSuccessors,
        PostGateProposedRunSuccessor[] ProposedDagFacadeSeamSuccessors,
        PostGateDagFacadeCompleteEvidence DagFacadeCompleteEvidence,
        PostGateApprovedRunSuccessor[] ApprovedDagRunSuccessors,
        PostGateSupersededPredecessor[] SupersededDagRunPredecessors,
        PostGateRunApprovalEvidence ApprovedDagRunEvidence,
        PostGateDagRunCompleteEvidence DagRunCompleteEvidence,
        PostGateAmendment[] Amendments,
        EphemeralRetentionContractEvidence EphemeralRetentionContractEvidence,
        EphemeralRetentionCanonicalEvidence EphemeralRetentionCanonicalEvidence,
        EphemeralRetentionOwnershipEvidence EphemeralRetentionOwnershipEvidence,
        EphemeralRetentionOwnershipEvidence EphemeralRetentionPolicyEvidence,
        EphemeralRetentionFinalEvidence EphemeralRetentionFinalEvidence,
        SourcePendingAmendment[] SourcePendingAmendments,
        string ArtifactPath,
        string ArtifactNormalizedSha256);

    private sealed record EphemeralRetentionContractEvidence(
        string CheckpointCommit, string CheckpointParent, string CheckpointTree,
        string ApprovalEvidenceCommit, string VerdictPath, string VerdictSha256,
        string ArtifactPath, string ArtifactNormalizedSha256);

    private sealed record EphemeralRetentionOwnershipEvidence(
        string CheckpointCommit, string CheckpointParent, string CheckpointTree,
        string ApprovalEvidenceCommit, string VerdictPath, string VerdictSha256);

    private sealed record EphemeralRetentionFinalEvidence(
        string CheckpointCommit, string CheckpointFirstParent, string CheckpointSecondParent,
        string CheckpointTree, string ApprovalEvidenceCommit, string VerdictPath, string VerdictSha256);

    private sealed record EphemeralRetentionCanonicalEvidence(
        string CheckpointCommit, string CheckpointParent, string CheckpointTree,
        string ApprovalEvidenceCommit, string VerdictPath, string VerdictSha256,
        string ArtifactPath, string ArtifactNormalizedSha256);

    private sealed record SourcePendingAmendment(
        string Id, string OwningChange, string Capability, string Stage,
        int DeclaredRequirementCount, int PendingCanonicalOperationCount,
        string[] RequirementIdentities, string ContractApprovalTask, string ContractCheckpointTask,
        string CanonicalPreparationTask, string CanonicalReviewTask,
        string[] NumberedRequirementPaths, string[] AcceptanceCriteriaPaths, string[] SourceTasks,
        string? CanonicalApprovalEvidencePath, string? SourceApprovalEvidencePath, string? OwnershipApprovalEvidencePath,
        string AuthoringCompanionDisposition);

    private sealed record PostGateHistoricalArtifact(
        string Change, string RelativePath, string NormalizedSha256);

    private sealed record PostGateProposedRunSuccessor(
        string Capability,
        string Requirement,
        string Change,
        string PredecessorChange,
        string PredecessorOperation,
        string SuccessorOperation,
        string Stage,
        string TurnsGreenTask,
        string PredecessorBlockSha256,
        string ProposedBlockSha256);

    private sealed record PostGateApprovedRunSuccessor(
        string Capability, string Requirement, string Change, string PredecessorChange,
        string PredecessorOperation, string SuccessorOperation, string Stage, string TurnsGreenTask,
        string PredecessorBlockSha256, string ProposedBlockSha256, string CanonicalBlockSha256);

    private sealed record PostGateRunApprovalEvidence(
        string Stage, string ReviewedCheckpointCommit, string ReviewedCheckpointTree,
        string ApprovalEvidenceCommit, string ApprovalVerdictPath, string ApprovalVerdictSha256,
        string CanonicalSyncTask, string RegistryTransitionTask, string AddendumRelativePath,
        string AddendumSha256, string WithdrawalPolicy, string ArchivalPolicy);

    private sealed record PostGateDagRunCompleteEvidence(
        string CheckpointCommit, string CheckpointTree, string ApprovalEvidenceCommit,
        string ApprovalVerdictPath, string ApprovalVerdictSha256);

    private sealed record PostGateSupersededPredecessor(
        string Change, string Capability, string Requirement, string Operation,
        string DeltaBlockSha256, string CanonicalBlockSha256);

    private sealed record PostGateRuntimeViewSuccessor(
        string Capability,
        string Requirement,
        string Change,
        string PredecessorChange,
        string PredecessorOperation,
        string SuccessorOperation,
        string Stage,
        string TurnsGreenTask,
        string PredecessorBlockSha256,
        string ProposedBlockSha256);

    private sealed record PostGateCompleteEvidence(
        string Stage,
        string ReviewedCheckpointCommit,
        string ReviewedCheckpointTree,
        string ApprovalEvidenceCommit,
        string ApprovalVerdictPath,
        string ApprovalVerdictSha256,
        string RefreezeManifestPath,
        string RefreezeManifestSha256,
        string ReviewRequestPath,
        string ReviewRequestSha256,
        int ImplementationTaskCount,
        string[] ImplementationTasks,
        string[] ExecutableEvidencePaths);

    private sealed record PostGateProposedSuccessor(
        string Change,
        string PredecessorChange,
        string Capability,
        string Requirement,
        string PredecessorOperation,
        string SuccessorOperation,
        string Stage,
        string TurnsGreenTask);

    private sealed record PostGateApprovedPendingEvidence(
        string Stage,
        string ReviewedCheckpointCommit,
        string ApprovalEvidenceCommit,
        string ApprovalVerdictPath,
        string ApprovalVerdictSha256,
        string ApprovalTask,
        string CanonicalSyncTask,
        string RegistryTransitionTask,
        string ImplementationTask);

    private sealed record PostGateApprovedPendingSuccessor(
        string Capability,
        string Requirement,
        string Stage,
        string HistoricalCanonicalBlockSha256,
        string CanonicalBlockSha256);

    private sealed record PostGateAmendment(
        string Id,
        string OwningChange,
        string Capability,
        int DeclaredRequirementCount,
        int PendingCanonicalOperationCount,
        string[] RequirementIdentities,
        PostGateTaskReference OriginalApprovalTask,
        PostGateTaskReference OriginalCanonicalSyncTask,
        PostGateTaskReference AmendmentApprovalTask,
        PostGateTaskReference CanonicalReconciliationTask,
        PostGateTaskReference NumberedRequirementTask,
        PostGateTaskReference AcceptanceCriteriaTask,
        int ImplementationTaskCount,
        PostGateTaskReference[] ImplementationTasks,
        PostGateTaskReference RefreezeTask,
        string[] NumberedRequirementPaths,
        string[] AcceptanceCriteriaPaths,
        string[] ExecutableEvidencePaths,
        string AmendmentApprovalEvidencePath,
        string RefreezeEvidencePath,
        string IndependentApprovalEvidencePath);

    private sealed record PostGateTaskReference(
        string Change,
        string Task,
        string ExpectedState);

    private sealed record HistoricalCanonicalRemoval(
        string Capability,
        string Requirement,
        string SourcePath,
        string CanonicalBlockSha256,
        string CanonicalBlock);

    private sealed record GitResult(
        int ExitCode,
        string StandardOutput,
        string StandardError);

    private sealed record ReviewManifestProvenanceCheckpoint(
        int SchemaVersion,
        ActiveReviewFreeze? ActiveFreeze,
        RejectedReviewFreeze[] RejectedFreezes,
        ArchivedReviewFreeze[] ArchivedFreezes,
        ReviewManifestProvenanceEntry[] Entries);

    private sealed record ActiveReviewFreeze(
        string Task,
        string RequestPath,
        string ManifestPath,
        string Disposition,
        string BaseCommit,
        string[] ContentRecordExcludedPaths,
        int ContentRecordBytes,
        string ContentRecordSha256);

    private sealed record RejectedReviewFreeze(
        string Id,
        string RequestPath,
        int RequestBytes,
        string RequestSha256,
        string RequestManifestPath,
        string ManifestPath,
        string Disposition,
        int LineCount,
        int ManifestBytes,
        string ManifestSha256,
        string BaseCommit,
        string VerdictPath,
        int VerdictBytes,
        string VerdictSha256);
    private sealed record ArchivedReviewFreeze(
        string Id,
        string Authority,
        string AuthorityEvidencePath,
        string RequestPath,
        string ManifestPath,
        string Disposition,
        int LineCount,
        int ManifestBytes,
        string ManifestSha256,
        string FrozenRawPorcelainSha256,
        string PathSortedSha256,
        string BaseCommit,
        string CheckpointCommit,
        string CheckpointTree,
        string[] ContentRecordExcludedPaths,
        int ContentRecordBytes,
        string ContentRecordSha256);

    private sealed record ReviewManifestProvenanceEntry(
        string Task,
        string RequestPath,
        string ManifestPath,
        string Disposition,
        int LineCount,
        int ManifestBytes,
        string ManifestSha256,
        string FrozenRawPorcelainSha256,
        string PathSortedSha256,
        string BaseCommit,
        string? CheckpointCommit,
        string? CheckpointTree,
        string? ApprovalEvidenceCommit,
        string? ReviewedTargetCommit,
        string? ReviewedTargetTree,
        string[] PreApprovalContentCommits,
        int HistoricalDirtyContentRecordBytes,
        string HistoricalDirtyContentRecordSha256,
        HistoricalContentRecordRow[] HistoricalDirtyContentRecordRows,
        string[] CurrentWorktreeMatchPaths,
        int? CheckpointBlobContentRecordBytes,
        string? CheckpointBlobContentRecordSha256,
        string ReviewState,
        string? StateEvidencePath,
        ReviewVerdictEvidence[] VerdictEvidence);

    private sealed record HistoricalContentRecordRow(
        string Status,
        string Path,
        int Bytes,
        string Sha256);

    private sealed record ReviewVerdictEvidence(
        string Path,
        string Verdict,
        string Sha256);

    private sealed record ReviewManifest(
        byte[] Bytes,
        string[] Lines);

    private sealed record HistoricalRemovalIdentity(
        string Capability,
        string Requirement);

    private sealed record ActiveSynchronizedRemovalSet(
        IReadOnlyCollection<HistoricalRemovalIdentity> Entries);

    private sealed record PermanentHistoricalRemovalCatalog(
        IReadOnlyCollection<HistoricalRemovalIdentity> Entries);

    private sealed record RequirementOwner(
        string Change,
        string Capability,
        string Requirement,
        string Operation);
}
