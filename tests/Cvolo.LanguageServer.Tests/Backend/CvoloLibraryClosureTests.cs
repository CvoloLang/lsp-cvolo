using Cvolo.Compiler.Tooling;
using Cvolo.LanguageServer.Core;
using Cvolo.LanguageServer.Core.Documents;
using Cvolo.LanguageServer.Core.Logging;
using Cvolo.LanguageServer.Cvolo;
using Cvolo.LanguageServer.Tests.TestSupport;
using Xunit;

namespace Cvolo.LanguageServer.Tests.Backend;

public class CvoloLibraryClosureTests : IDisposable
{
    private readonly TestWorkspace _workspace;
    private readonly RecordingCoreLogger _logger;
    private readonly CvoloLanguageBackend _backend;

    public CvoloLibraryClosureTests()
    {
        _workspace = TestWorkspace.CreateProject(["main.cvl"], _ => "int Main() { return 0; }\n");
        _logger = new RecordingCoreLogger();
        _backend = new CvoloLanguageBackend([_workspace.DirectoryPath], null, _logger);
    }

    public void Dispose()
    {
        _workspace.Dispose();
    }

    private DocumentUri MainUri => DocumentUri.Create(_workspace.PathOf("main.cvl"));

    private static bool IsConsole(DocumentSnapshot document) =>
        document.FilePath.EndsWith(Path.Combine("System", "Console.cvl"), StringComparison.OrdinalIgnoreCase);

    [Fact]
    public void BodyOnlyEdit_DoesNotRediscoverProject()
    {
        var project = (CvoloProjectSession)_backend.OpenProject(MainUri)!;
        var handle = _backend.Resolve(project, MainUri);
        CvoloProject original = project.Project;

        var first = (ToolingBackendSnapshot)_backend.UpdateDocument(project, handle, "int Main() { return 1; }\n");
        var second = (ToolingBackendSnapshot)_backend.UpdateDocument(project, handle, "int Main() { return 2; }\n");

        Assert.Same(original, project.Project);
        Assert.True(second.Generation > first.Generation);
    }

    [Fact]
    public void UsingFollowedByBodyEdit_DoesNotRediscoverProject()
    {
        var project = (CvoloProjectSession)_backend.OpenProject(MainUri)!;
        var handle = _backend.Resolve(project, MainUri);
        _backend.UpdateDocument(project, handle, "using System;\nint Main() { return 0; }\n");
        CvoloProject original = project.Project;

        _backend.UpdateDocument(project, handle, "using System;\nint Main() { return 1; }\n");

        Assert.Same(original, project.Project);
    }

    [Fact]
    public void DidChangeAddingUsing_AdvancesClosureWithoutRestart()
    {
        var project = _backend.OpenProject(MainUri)!;
        var handle = _backend.Resolve(project, MainUri);
        const string edited = "using System;\nint Main() { Console.WriteLine(\"hi\"); return 0; }\n";

        var snapshot = (ToolingBackendSnapshot)_backend.UpdateDocument(project, handle, edited);

        Assert.Contains(snapshot.Snapshot.Documents.Values, IsConsole);
        Assert.Equal(edited, snapshot.Snapshot.GetDocument(((CvoloDocumentHandle)handle).DocumentId).Text.ToString());
        Assert.Equal("int Main() { return 0; }\n", File.ReadAllText(MainUri.LocalPath));

        var consolePath = snapshot.Snapshot.Documents.Values.Single(IsConsole).FilePath;
        Assert.True(_backend.TryResolveDocument(project, DocumentUri.Create(consolePath), out _));
    }

    [Fact]
    public void StagedImportClosure_PublishesProjectOnlyOnCommit()
    {
        var session = (CvoloProjectSession)_backend.OpenProject(MainUri)!;
        var handle = _backend.Resolve(session, MainUri);
        var original = session.Project;
        var before = (ToolingBackendSnapshot)_backend.CaptureCurrentSnapshot(session);

        var (staged, generation) = _backend.StageDocumentUpdate(session, handle,
            "using System;\nint Main() { Console.WriteLine(\"hi\"); return 0; }\n");

        var next = (ToolingBackendSnapshot)staged;
        Assert.Contains(next.Snapshot.Documents.Values, IsConsole);
        Assert.Same(original, session.Project);
        Assert.Same(before.Snapshot, session.Current);
        Assert.Equal(before.Generation, session.Generation);
        Assert.DoesNotContain(session.Project.InitialSnapshot.Documents.Values, IsConsole);

        _backend.CommitDocumentUpdate(session, handle, staged, generation);

        Assert.NotSame(original, session.Project);
        Assert.Same(next.Snapshot, session.Project.InitialSnapshot);
        Assert.Same(next.Snapshot, session.Current);
        Assert.Equal(generation, session.Generation);
        Assert.True(_backend.IsCurrentSnapshot(session, staged));
    }

    [Fact]
    public async Task PublishedSnapshotReads_DoNotWaitForProjectWriter()
    {
        var session = (CvoloProjectSession)_backend.OpenProject(MainUri)!;
        var handle = _backend.Resolve(session, MainUri);
        var before = (ToolingBackendSnapshot)_backend.CaptureCurrentSnapshot(session);
        var original = session.Project;
        var staged = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim(false);

        Task writer = Task.Run(() =>
        {
            lock (session.Gate)
            {
                var (candidate, generation) = _backend.StageDocumentUpdate(session, handle,
                    "using System;\nint Main() { Console.WriteLine(\"hi\"); return 0; }");
                staged.TrySetResult();
                if (!release.Wait(TimeSpan.FromSeconds(15)))
                    throw new TimeoutException("Snapshot reader did not release the writer.");

                Assert.True(_backend.CommitDocumentUpdate(session, handle, candidate, generation));
            }
        });

        try
        {
            await staged.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await Task.Run(() =>
            {
                var published = session.CapturePublished();
                var captured = (ToolingBackendSnapshot)_backend.CaptureCurrentSnapshot(session);

                Assert.Same(original, published.Project);
                Assert.Same(before.Snapshot, published.Snapshot);
                Assert.Equal(before.Generation, published.Generation);
                Assert.Same(before.Snapshot, captured.Snapshot);
                Assert.Equal(before.Generation, captured.Generation);
                Assert.True(_backend.IsCurrentSnapshot(session, before));
                _backend.IsAnalysisReady(session);
            }).WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally
        {
            release.Set();
            await writer.WaitAsync(TimeSpan.FromSeconds(10));
        }

        var committed = session.CapturePublished();
        Assert.NotSame(original, committed.Project);
        Assert.Same(committed.Project.InitialSnapshot, committed.Snapshot);
        Assert.Equal(before.Generation + 1, committed.Generation);
        Assert.Contains(committed.Snapshot.Documents.Values, IsConsole);
        Assert.False(_backend.IsCurrentSnapshot(session, before));
    }

    [Fact]
    public void StaleStagedImportClosure_DoesNotReplaceCommittedProject()
    {
        var session = (CvoloProjectSession)_backend.OpenProject(MainUri)!;
        var handle = _backend.Resolve(session, MainUri);
        var original = session.Project;
        var (staged, generation) = _backend.StageDocumentUpdate(session, handle,
            "using System;\nint Main() { Console.WriteLine(\"hi\"); return 0; }\n");

        var committed = (ToolingBackendSnapshot)_backend.UpdateDocument(session, handle, "int Main() { return 1; }\n");
        _backend.CommitDocumentUpdate(session, handle, staged, generation);

        Assert.Same(original, session.Project);
        Assert.Same(committed.Snapshot, session.Current);
        Assert.Equal(committed.Generation, session.Generation);
        Assert.DoesNotContain(session.Current.Documents.Values, IsConsole);
        Assert.DoesNotContain(session.Project.InitialSnapshot.Documents.Values, IsConsole);
    }

    [Fact]
    public void CompetingStagedSnapshots_OnlyCommittedCandidateIsCurrent()
    {
        var session = (CvoloProjectSession)_backend.OpenProject(MainUri)!;
        var handle = _backend.Resolve(session, MainUri);

        var (first, firstGeneration) = _backend.StageDocumentUpdate(session, handle, "int Main() { return 1; }");
        var (second, secondGeneration) = _backend.StageDocumentUpdate(session, handle, "int Main() { return 2; }");

        Assert.Equal(firstGeneration, secondGeneration);
        Assert.True(_backend.CommitDocumentUpdate(session, handle, first, firstGeneration));
        Assert.False(_backend.CommitDocumentUpdate(session, handle, second, secondGeneration));
        Assert.True(_backend.IsCurrentSnapshot(session, first));
        Assert.False(_backend.IsCurrentSnapshot(session, second));
    }

    [Fact]
    public void DidChangeRemovingUsing_AdvancesClosureCoherently()
    {
        var project = _backend.OpenProject(MainUri)!;
        var handle = _backend.Resolve(project, MainUri);
        _backend.UpdateDocument(project, handle, "using System;\nint Main() { Console.WriteLine(\"hi\"); return 0; }\n");

        var snapshot = (ToolingBackendSnapshot)_backend.UpdateDocument(project, handle, "int Main() { return 0; }\n");

        Assert.DoesNotContain(snapshot.Snapshot.Documents.Values, IsConsole);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ReimportingSdk_PreservesDocumentIdentity(bool staged)
    {
        var session = (CvoloProjectSession)_backend.OpenProject(MainUri)!;
        var handle = _backend.Resolve(session, MainUri);
        const string imported = "using System;\nint Main() { Console.WriteLine(\"hi\"); return 0; }\n";
        const string removed = "int Main() { return 0; }\n";

        ToolingBackendSnapshot Apply(string text)
        {
            if (!staged)
                return (ToolingBackendSnapshot)_backend.UpdateDocument(session, handle, text);

            var (snapshot, generation) = _backend.StageDocumentUpdate(session, handle, text);
            _backend.CommitDocumentUpdate(session, handle, snapshot, generation);
            return (ToolingBackendSnapshot)snapshot;
        }

        var first = Apply(imported);
        var console = Assert.Single(first.Snapshot.Documents.Values, IsConsole);

        var second = Apply(removed);
        Assert.DoesNotContain(second.Snapshot.Documents.Values, IsConsole);

        var third = Apply(imported);
        var reimported = Assert.Single(third.Snapshot.Documents.Values, IsConsole);
        Assert.Equal(console.Id, reimported.Id);
        Assert.Equal(first.Snapshot.ProjectId, third.Snapshot.ProjectId);
        Assert.Contains(first.Snapshot.Documents.Values, IsConsole);
        Assert.DoesNotContain(second.Snapshot.Documents.Values, IsConsole);
    }

    [Fact]
    public void ClosedFileChanges_RefreshSdkClosureWithoutLosingOpenOverlay()
    {
        using var workspace = TestWorkspace.CreateProject(["main.cvl", "helper.cvl", "other.cvl"], file => file switch
        {
            "main.cvl" => "int Main() { return 0; }\n",
            "helper.cvl" => "int Helper() { return 1; }\n",
            _ => "int Other() { return 2; }\n",
        });
        var backend = new CvoloLanguageBackend([workspace.DirectoryPath], null, _logger);
        var mainUri = DocumentUri.Create(workspace.PathOf("main.cvl"));
        var helperUri = DocumentUri.Create(workspace.PathOf("helper.cvl"));
        var otherUri = DocumentUri.Create(workspace.PathOf("other.cvl"));
        var session = (CvoloProjectSession)backend.OpenProject(mainUri)!;
        var main = (CvoloDocumentHandle)backend.Resolve(session, mainUri);
        var helper = (CvoloDocumentHandle)backend.Resolve(session, helperUri);
        var other = (CvoloDocumentHandle)backend.Resolve(session, otherUri);
        const string overlay = "int Main() { return Helper() + Other(); }\n";
        const string imported = "using System;\nint Helper() { Console.WriteLine(\"hi\"); return 1; }\n";
        const string otherEdited = "int Other() { return 42; }\n";

        var before = (ToolingBackendSnapshot)backend.UpdateDocument(session, main, overlay);
        Assert.DoesNotContain(before.Snapshot.Documents.Values, IsConsole);

        File.WriteAllText(helperUri.LocalPath, imported);
        File.WriteAllText(otherUri.LocalPath, otherEdited);
        var after = (ToolingBackendSnapshot)backend.SynchronizeClosedDocuments(session, [main]);

        Assert.Equal(before.Generation + 1, after.Generation);
        var console = Assert.Single(after.Snapshot.Documents.Values, IsConsole);
        Assert.True(backend.TryResolveDocument(session, DocumentUri.Create(console.FilePath), out _));
        Assert.Equal(overlay, after.Snapshot.GetDocument(main.DocumentId).Text.ToString());
        Assert.Equal(imported, after.Snapshot.GetDocument(helper.DocumentId).Text.ToString());
        Assert.Equal(otherEdited, after.Snapshot.GetDocument(other.DocumentId).Text.ToString());
        Assert.Equal("int Main() { return 0; }\n", File.ReadAllText(mainUri.LocalPath));
        Assert.DoesNotContain(before.Snapshot.Documents.Values, IsConsole);
        Assert.Equal("int Helper() { return 1; }\n", before.Snapshot.GetDocument(helper.DocumentId).Text.ToString());

        var unchanged = (ToolingBackendSnapshot)backend.SynchronizeClosedDocuments(session, [main]);
        Assert.Equal(after.Generation, unchanged.Generation);
        Assert.Same(after.Snapshot, unchanged.Snapshot);

        File.WriteAllText(helperUri.LocalPath, "int Helper() { return 1; }\n");
        var removed = (ToolingBackendSnapshot)backend.SynchronizeClosedDocuments(session, [main]);

        Assert.Equal(after.Generation + 1, removed.Generation);
        Assert.DoesNotContain(removed.Snapshot.Documents.Values, IsConsole);
        Assert.Equal(overlay, removed.Snapshot.GetDocument(main.DocumentId).Text.ToString());
        Assert.Equal(otherEdited, removed.Snapshot.GetDocument(other.DocumentId).Text.ToString());
        Assert.Contains(after.Snapshot.Documents.Values, IsConsole);
    }

    [Fact]
    public void StagedClosedRefresh_DiscardsDiskCandidateWhenDocumentOpens()
    {
        using var workspace = TestWorkspace.CreateProject(["main.cvl", "helper.cvl"], file =>
            file == "main.cvl" ? "int Main() { return 0; }\n" : "int Helper() { return 1; }\n");
        var backend = new CvoloLanguageBackend([workspace.DirectoryPath], null, _logger);
        var mainUri = DocumentUri.Create(workspace.PathOf("main.cvl"));
        var helperUri = DocumentUri.Create(workspace.PathOf("helper.cvl"));
        var session = (CvoloProjectSession)backend.OpenProject(mainUri)!;
        var main = backend.Resolve(session, mainUri);
        var helper = (CvoloDocumentHandle)backend.Resolve(session, helperUri);
        var before = (ToolingBackendSnapshot)backend.CaptureCurrentSnapshot(session);
        const string disk = "using System;\nint Helper() { Console.WriteLine(\"hi\"); return 1; }\n";
        const string overlay = "int Helper() { return 42; }\n";

        File.WriteAllText(helperUri.LocalPath, disk);
        var candidate = (ToolingBackendSnapshot)backend.StageClosedDocumentSynchronization(session, before, [main]);

        Assert.Contains(candidate.Snapshot.Documents.Values, IsConsole);
        Assert.True(backend.IsCurrentSnapshot(session, before));
        Assert.DoesNotContain(session.Current.Documents.Values, IsConsole);

        var opened = (ToolingBackendSnapshot)backend.UpdateDocument(session, helper, overlay);
        Assert.False(backend.CommitClosedDocumentSynchronization(session, before, candidate, [main], out _));
        Assert.True(backend.IsCurrentSnapshot(session, opened));

        var refreshed = (ToolingBackendSnapshot)backend.SynchronizeClosedDocuments(session, [main, helper]);
        Assert.Same(opened.Snapshot, refreshed.Snapshot);
        Assert.Equal(opened.Generation, refreshed.Generation);
        Assert.Equal(overlay, refreshed.Snapshot.GetDocument(helper.DocumentId).Text.ToString());
        Assert.DoesNotContain(refreshed.Snapshot.Documents.Values, IsConsole);
        Assert.Equal(disk, File.ReadAllText(helperUri.LocalPath));
    }

    [Fact]
    public void ClosureRefresh_PreservesOtherUnsavedDocuments()
    {
        using var workspace = TestWorkspace.CreateProject(["main.cvl", "helper.cvl"], file =>
            file == "main.cvl" ? "int Main() { return 0; }\n" : "int Helper() { return 1; }\n");
        var backend = new CvoloLanguageBackend([workspace.DirectoryPath], null, _logger);
        var mainUri = DocumentUri.Create(workspace.PathOf("main.cvl"));
        var helperUri = DocumentUri.Create(workspace.PathOf("helper.cvl"));
        var session = (CvoloProjectSession)backend.OpenProject(mainUri)!;
        var main = backend.Resolve(session, mainUri);
        var helper = (CvoloDocumentHandle)backend.Resolve(session, helperUri);
        const string unsaved = "int Helper() { return 42; }\n";

        var before = (ToolingBackendSnapshot)backend.UpdateDocument(session, helper, unsaved);
        var after = (ToolingBackendSnapshot)backend.UpdateDocument(session, main,
            "using System;\nint Main() { Console.WriteLine(\"hi\"); return Helper(); }\n");

        Assert.Contains(after.Snapshot.Documents.Values, IsConsole);
        Assert.Equal(unsaved, after.Snapshot.GetDocument(helper.DocumentId).Text.ToString());
        Assert.Equal(unsaved, before.Snapshot.GetDocument(helper.DocumentId).Text.ToString());
        Assert.Equal("int Helper() { return 1; }\n", File.ReadAllText(helperUri.LocalPath));
    }

    [Fact]
    public void DefinitionIntoSelectedStd_UsesRealSourceFileUri()
    {
        var project = _backend.OpenProject(MainUri)!;
        var handle = _backend.Resolve(project, MainUri);
        const string edited = "using System;\nint Main() { Console.WriteLine(\"hi\"); return 0; }\n";
        _backend.UpdateDocument(project, handle, edited);
        var snapshot = (ToolingBackendSnapshot)_backend.CaptureCurrentSnapshot(project);

        var symbol = snapshot.Snapshot
            .GetDocument(((CvoloDocumentHandle)handle).DocumentId)
            .GetSymbolAtPosition(edited.IndexOf("WriteLine", StringComparison.Ordinal));

        Assert.NotNull(symbol);
        var definitions = snapshot.Snapshot.GetDefinitions(symbol!.SymbolId);
        Assert.NotEmpty(definitions);
        var document = snapshot.Snapshot.GetDocument(definitions[0].DocumentId);
        Assert.True(IsConsole(document));
        Assert.True(File.Exists(document.FilePath));
    }

    [Fact]
    public void CoreOnlyProject_HasNoFalseDiagnostics()
    {
        var project = _backend.OpenProject(MainUri)!;
        var handle = _backend.Resolve(project, MainUri);
        var snapshot = (ToolingBackendSnapshot)_backend.CaptureCurrentSnapshot(project);

        var diagnostics = snapshot.Snapshot
            .GetDocument(((CvoloDocumentHandle)handle).DocumentId)
            .GetDiagnostics();

        Assert.DoesNotContain(diagnostics, diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
    }

    [Fact]
    public void ClosureChangingEdit_AdvancesGeneration_AndInvalidatesOldSnapshot()
    {
        var project = _backend.OpenProject(MainUri)!;
        var handle = _backend.Resolve(project, MainUri);
        var before = (ToolingBackendSnapshot)_backend.CaptureCurrentSnapshot(project);

        var after = (ToolingBackendSnapshot)_backend.UpdateDocument(
            project,
            handle,
            "using System;\nint Main() { Console.WriteLine(\"hi\"); return 0; }\n");

        Assert.False(_backend.IsCurrentSnapshot(project, before));
        Assert.True(_backend.IsCurrentSnapshot(project, after));
    }

    [Fact]
    public void DefinitionIntoFloatSdk_DidOpen_ReusesOwnerWithoutDuplicateDefinitions()
    {
        // The VS Code client issues textDocument/didOpen for the real SDK file
        // returned by F12. That file must remain in the original compilation
        // universe, not be treated as another independent project whose SDK
        // declarations collide with its own source.
        var mathPath = Path.Combine(AppContext.BaseDirectory, "libraries", "System", "Math");
        Assert.True(Directory.Exists(mathPath), "Tooling bundle must include System.Math sources");
        var candidates = Directory.GetFiles(mathPath, "Float.cvl", SearchOption.AllDirectories);
        var floatPath = Assert.Single(candidates);
        var floatUri = DocumentUri.Create(floatPath);

        var project = _backend.OpenProject(MainUri)!;
        var handle = _backend.Resolve(project, MainUri);
        // Explicit import is essential: this Tooling version does not add the SDK
        // module to the document universe from an arbitrary fully-qualified call alone.
        const string source = "using System.Math.Float;\nfloat CosF(float value) { return System.Math.Float.Cos(value); }";
        var updated = (ToolingBackendSnapshot)_backend.UpdateDocument(project, handle, source);

        Assert.Contains(updated.Snapshot.Documents.Values,
            document => string.Equals(document.FilePath, floatPath,
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal));

        var owner = _backend.OpenProject(floatUri);
        Assert.Same(project, owner);
        Assert.True(_backend.TryResolveDocument(owner!, floatUri, out var floatHandle));

        // didOpen is not just OpenProject: the document store also applies the
        // editor text through UpdateDocument, creating a new semantic generation.
        var opened = (ToolingBackendSnapshot)_backend.UpdateDocument(
            owner!, floatHandle, File.ReadAllText(floatPath));
        var stdDocument = opened.Snapshot.GetDocument(((CvoloDocumentHandle)floatHandle).DocumentId);
        Assert.DoesNotContain(stdDocument.GetDiagnostics(), diagnostic => diagnostic.Id == "CVL4045");

        // didClose restores the disk baseline; reopening must not retain
        // phantom duplicate declarations from the F12 navigation.
        var closed = (ToolingBackendSnapshot)_backend.RestoreBaseline(owner!, floatHandle);
        var reopened = (ToolingBackendSnapshot)_backend.UpdateDocument(
            owner!, floatHandle, File.ReadAllText(floatPath));
        var reopenedDocument = reopened.Snapshot.GetDocument(((CvoloDocumentHandle)floatHandle).DocumentId);
        Assert.DoesNotContain(reopenedDocument.GetDiagnostics(), diagnostic => diagnostic.Id == "CVL4045");
    }

    [Fact]
    public void StagedBaselineRestore_UsesLatestDiskTextOnlyOnCommit()
    {
        var session = (CvoloProjectSession)_backend.OpenProject(MainUri)!;
        var handle = (CvoloDocumentHandle)_backend.Resolve(session, MainUri);
        const string overlay = "using System;\nint Main() { Console.WriteLine(\"hi\"); return 0; }";
        const string disk = "int Main() { return 42; }";

        var before = (ToolingBackendSnapshot)_backend.UpdateDocument(session, handle, overlay);
        File.WriteAllText(MainUri.LocalPath, disk);
        var (staged, generation) = _backend.StageBaselineRestore(session, handle);
        var candidate = (ToolingBackendSnapshot)staged;

        Assert.Same(before.Snapshot, session.Current);
        Assert.Equal(overlay, session.Current.GetDocument(handle.DocumentId).Text.ToString());
        Assert.Contains(session.Current.Documents.Values, IsConsole);
        Assert.Equal(disk, candidate.Snapshot.GetDocument(handle.DocumentId).Text.ToString());
        Assert.DoesNotContain(candidate.Snapshot.Documents.Values, IsConsole);
        Assert.True(_backend.CommitDocumentUpdate(session, handle, staged, generation));
        Assert.Same(candidate.Snapshot, session.Current);
        Assert.Equal(disk, session.Current.GetDocument(handle.DocumentId).Text.ToString());
        Assert.Contains(before.Snapshot.Documents.Values, IsConsole);
    }

    [Fact]
    public void RestoreBaseline_AfterSdkDocumentLeavesClosure_DoesNotReintroduceIt()
    {
        var session = (CvoloProjectSession)_backend.OpenProject(MainUri)!;
        var main = _backend.Resolve(session, MainUri);
        var imported = (ToolingBackendSnapshot)_backend.UpdateDocument(session, main,
            "using System;\nint Main() { Console.WriteLine(\"hi\"); return 0; }");
        var console = Assert.Single(imported.Snapshot.Documents.Values, IsConsole);
        var handle = _backend.Resolve(session, DocumentUri.Create(console.FilePath));

        var removed = (ToolingBackendSnapshot)_backend.UpdateDocument(session, main, "int Main() { return 0; }");
        Assert.DoesNotContain(removed.Snapshot.Documents.Values, IsConsole);

        var restored = (ToolingBackendSnapshot)_backend.RestoreBaseline(session, handle);

        Assert.Same(removed.Snapshot, restored.Snapshot);
        Assert.DoesNotContain(restored.Snapshot.Documents.Values, IsConsole);
        Assert.True(_backend.IsCurrentSnapshot(session, restored));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DetachedSdkEditor_PreservesTextAndRecoversOnReimport(bool closeWhileDetached)
    {
        var store = new DocumentStore(_backend, _logger);
        const string imported = "using System;\nint Main() { Console.WriteLine(\"hi\"); return 0; }";
        const string removed = "int Main() { return 0; }";
        Assert.NotNull(store.Open(MainUri, "cvolo", 1, imported));
        Assert.True(store.TryCapture(MainUri, out var initial));
        var snapshot = ((ToolingBackendSnapshot)initial.CurrentProjectSnapshot).Snapshot;
        var console = Assert.Single(snapshot.Documents.Values, IsConsole);
        var consoleUri = DocumentUri.Create(console.FilePath);
        string disk = console.Text.ToString();

        var opened = store.Open(consoleUri, "cvolo", 1, disk + "\n// first overlay");
        Assert.NotNull(opened);
        Assert.True(store.TryCapture(consoleUri, out var original));
        Assert.NotNull(store.ApplyChanges(MainUri, 2, [new DocumentChange(null, removed)]));

        Assert.False(store.TryCapture(consoleUri, out _));
        Assert.False(store.TryCaptureSemanticEdit(consoleUri, out _));
        const string suffix = "\n// edited while detached";
        Assert.NotNull(store.ApplyChanges(consoleUri, 2, [new DocumentChange(null, disk + suffix)]));
        Assert.True(store.TryGet(consoleUri, out var detached));
        Assert.Equal(disk + suffix, detached.Text);
        Assert.False(store.TryCapture(consoleUri, out _));
        Assert.True(store.TryCaptureDiagnosticRun(initial.Project, out var run));
        Assert.False(Assert.Single(run.Targets, target => target.Uri == consoleUri).IsSynchronized);

        if (closeWhileDetached)
            Assert.NotNull(store.Close(consoleUri));

        Assert.NotNull(store.ApplyChanges(MainUri, 3, [new DocumentChange(null, imported)]));
        Assert.True(store.TryCapture(MainUri, out var main));
        var current = ((ToolingBackendSnapshot)main.CurrentProjectSnapshot).Snapshot;
        Assert.Equal(closeWhileDetached ? disk : disk + suffix, current.GetDocument(console.Id).Text.ToString());

        if (!closeWhileDetached)
        {
            Assert.True(store.TryCapture(consoleUri, out var recovered));
            Assert.Equal(opened.SessionId, recovered.SessionId);
            Assert.Equal(2, recovered.Version.Value);
            Assert.Equal(disk + suffix, recovered.Document.Text);
            Assert.False(store.IsCurrent(original));
        }
    }

    [Fact]
    public void StdSourceWorkspace_DoesNotDuplicateBundledStd()
    {
        var stdPath = Path.Combine(AppContext.BaseDirectory, "libraries", "System", "Math", "Constants.cvl");
        Assert.True(File.Exists(stdPath), "the test host must ship the standard library");
        var stdUri = DocumentUri.Create(stdPath);
        var backend = new CvoloLanguageBackend([Path.GetDirectoryName(stdPath)!], null, _logger);

        var project = backend.OpenProject(stdUri);

        Assert.NotNull(project);
        Assert.True(backend.TryResolveDocument(project!, stdUri, out var handle));
        var snapshot = (ToolingBackendSnapshot)backend.CaptureCurrentSnapshot(project!);
        var document = snapshot.Snapshot.GetDocument(((CvoloDocumentHandle)handle).DocumentId);
        Assert.DoesNotContain(
            document.GetDiagnostics(),
            diagnostic => diagnostic.Message.Contains("Duplicate definition", StringComparison.Ordinal));
    }

    [Fact]
    public void NewLooseFileAddedAfterOpen_IsResolvedByRefreshingProject()
    {
        using var workspace = TestWorkspace.CreateDirectory();
        var memoryDirectory = Path.Combine(workspace.DirectoryPath, "Memory");
        Directory.CreateDirectory(memoryDirectory);
        var allocatorPath = Path.Combine(memoryDirectory, "Allocator.cvl");
        File.WriteAllText(allocatorPath, "int Allocate() { return 0; }\n");
        var backend = new CvoloLanguageBackend([workspace.DirectoryPath], null, _logger);
        var allocatorUri = DocumentUri.Create(allocatorPath);
        var project = backend.OpenProject(allocatorUri)!;
        Assert.True(backend.TryResolveDocument(project, allocatorUri, out _));

        var layoutPath = Path.Combine(memoryDirectory, "Layout.cvl");
        File.WriteAllText(layoutPath, "int Layout() { return 1; }\n");
        var layoutUri = DocumentUri.Create(layoutPath);

        Assert.True(backend.TryResolveDocument(project, layoutUri, out var handle));
        var snapshot = (ToolingBackendSnapshot)backend.CaptureCurrentSnapshot(project);
        Assert.Equal("int Layout() { return 1; }\n", snapshot.Snapshot.GetDocument(((CvoloDocumentHandle)handle).DocumentId).Text.ToString());
    }
}
