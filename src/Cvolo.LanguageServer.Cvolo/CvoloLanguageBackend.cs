using Cvolo.Compiler.Tooling;
using Cvolo.Compiler.Tooling.Completion;
using Cvolo.Compiler.Tooling.SignatureHelp;
using Cvolo.LanguageServer.Core.Backend;
using Cvolo.LanguageServer.Core.Completion;
using Cvolo.LanguageServer.Core.Diagnostics;
using Cvolo.LanguageServer.Core.Documents;
using Cvolo.LanguageServer.Core.Instrumentation;
using Cvolo.LanguageServer.Core.Logging;
using System.Collections.Concurrent;
using System.Diagnostics;
using CoreTextSpan = Cvolo.LanguageServer.Core.Diagnostics.TextSpan;
using ToolingTextSpan = Cvolo.Compiler.Tooling.TextSpan;

namespace Cvolo.LanguageServer.Cvolo;

/// <summary>
/// Adapts the Cvolo compiler tooling to the core backend boundary. Owns the
/// Cvolo workspace, per-project sessions (one immutable ProjectSnapshot per
/// project) and the serialization gate that keeps snapshot advancement safe
/// across concurrent requests for the same project.
/// </summary>
internal sealed partial class CvoloLanguageBackend(
    IReadOnlyList<string> workspaceFolders,
    string? fallbackRoot,
    ICoreLogger? logger = null,
    IReadOnlyList<string>? libraryPaths = null,
    ServerMetrics? metrics = null) : ILanguageBackend
{
    private readonly ICoreLogger _logger = logger ?? new NullCoreLogger();
    private readonly string? _fallbackRoot = fallbackRoot;
    private readonly IReadOnlyList<string> _libraryPaths = libraryPaths ?? Array.Empty<string>();
    private readonly ServerMetrics? _metrics = metrics;
    private readonly ConcurrentDictionary<string, CvoloProjectSession> _sessions = new();

    private void LogTiming(string operation, Stopwatch stopwatch, string detail, int thresholdMs = 50)
    {
        if (stopwatch.ElapsedMilliseconds >= thresholdMs)
            _logger.Write(CoreLogLevel.Debug, $"[perf] {operation} took {stopwatch.ElapsedMilliseconds} ms: {detail}");
        else
            _logger.Write(CoreLogLevel.Debug, $"[perf] {operation} took {stopwatch.ElapsedMilliseconds} ms: {detail}");
    }

    public BackendProject? OpenProject(DocumentUri document)
    {
        return OpenProject(document, out _);
    }

    public BackendProject? OpenProject(DocumentUri document, out BackendProjectLoadFailure? failure)
    {
        failure = null;
        var stopwatch = Stopwatch.StartNew();
        var boundary = SelectBoundary(document.LocalPath);
        ProjectDiscoveryResult discovery = ProjectDiscovery.FindProject(document.LocalPath, boundary);

        if (discovery.Status is ProjectDiscoveryStatus.NoProject or ProjectDiscoveryStatus.LooseWorkspace
            && TryFindOwningSession(document.LocalPath, out var owner))
        {
            return owner;
        }

        if (discovery.Status == ProjectDiscoveryStatus.AmbiguousProject)
        {
            var message = $"'{discovery.ProjectDirectory}' contains more than one .cvlproj. Select an unambiguous project directory.";
            failure = new BackendProjectLoadFailure(discovery.ProjectDirectory ?? document.LocalPath, message);
            _logger.Write(CoreLogLevel.Warning, $"Ambiguous project for '{document}': {message}");
            return null;
        }

        if (discovery.ProjectDirectory is null)
        {
            failure = new BackendProjectLoadFailure(document.LocalPath, "No filesystem root could be selected.");
            _logger.Write(CoreLogLevel.Warning, $"No filesystem root could be selected for '{document}'.");
            return null;
        }

        var root = Path.GetFullPath(discovery.ProjectDirectory);
        var sessionKey = discovery.Status == ProjectDiscoveryStatus.LooseWorkspace
            ? "loose:" + root
            : "project:" + root;

        try
        {
            CvoloProjectSession projectSession = _sessions.GetOrAdd(
                sessionKey,
                _ => CreateSession(root, discovery.Status == ProjectDiscoveryStatus.LooseWorkspace));

            CvoloProjectSession result = CreatePackageSession(projectSession, document.LocalPath) ?? projectSession;
            LogTiming("OpenProject", stopwatch, $"document='{document.LocalPath}', root='{root}', status={discovery.Status}, documents={result.Current.Documents.Count}, generation={result.Generation}", 100);
            return result;
        }
        catch (Exception ex)
        {
            var mode = discovery.Status == ProjectDiscoveryStatus.LooseWorkspace ? "loose workspace" : "Cvolo project";
            _logger.Write(CoreLogLevel.Error, $"Opening {mode} '{root}' failed: {ex.Message}");
            // Tooling exposes the exception message across its public boundary.
            // Preserve a compiler diagnostic prefix without referencing packaging internals.
            var separator = ex.Message.IndexOf(':');
            string? code = null;
            if (separator > 0)
            {
                var prefix = ex.Message[..separator];
                if (System.Text.RegularExpressions.Regex.IsMatch(prefix, @"^CVL[A-Z]*[0-9]{4}$"))
                    code = prefix;
            }

            failure = new BackendProjectLoadFailure(root, ex.Message, code);
            return null;
        }
    }

    private CvoloProjectSession? CreatePackageSession(CvoloProjectSession owner, string filePath)
    {
        var project = owner.CapturePublished().Project;
        if (!project.InitialSnapshot.TryGetPackageSource(filePath, out PackageSourceDocument source))
        {
            return null;
        }

        var packageKey = "package:" + project.ProjectPath + ":" + source.PackageId + ":" + source.Version;

        return _sessions.GetOrAdd(packageKey, _ => BuildPackageSession(project, source));
    }

    private CvoloProjectSession BuildPackageSession(CvoloProject owner, PackageSourceDocument source)
    {
        var stopwatch = Stopwatch.StartNew();
        IReadOnlyList<PackageSourceDocument> sources = owner.InitialSnapshot.GetPackageSources(source.PackageId, source.Version);
        var workspace = CvoloWorkspace.Create();
        var project = workspace.OpenPackageSource(owner.ProjectPath, sources);
        _logger.Write(
            CoreLogLevel.Info,
            $"Opened package source session '{source.PackageId}@{source.Version}' for '{owner.ProjectPath}'.");
        LogTiming("BuildPackageSession", stopwatch, $"package='{source.PackageId}@{source.Version}', sources={sources.Count}, owner='{owner.ProjectPath}'", 100);
        return new CvoloProjectSession(workspace, project, isPackageSource: true)
        {
            Analysis = new GenerationAnalysisRegistry(_metrics),
        };
    }

    private bool TryFindOwningSession(string path, out CvoloProjectSession session)
    {
        foreach (var candidate in _sessions.Values)
        {
            if (candidate.Project.TryGetDocumentId(path, out _))
            {
                session = candidate;
                return true;
            }
        }

        session = null!;
        return false;
    }

    public bool TryResolveDocument(BackendProject project, DocumentUri document, out BackendDocumentHandle handle)
    {
        var stopwatch = Stopwatch.StartNew();
        var session = (CvoloProjectSession)project;
        if (session.Project.TryGetDocumentId(document.LocalPath, out DocumentId documentId))
        {
            handle = new CvoloDocumentHandle(documentId, document.LocalPath);
            LogTiming("TryResolveDocument", stopwatch, $"document='{document.LocalPath}', project='{session.Project.ProjectPath}', refreshed=false", 50);
            return true;
        }

        if (IsUnderProject(session.Project.ProjectPath, document.LocalPath)
            && TryRefreshSession(session)
            && session.Project.TryGetDocumentId(document.LocalPath, out documentId))
        {
            handle = new CvoloDocumentHandle(documentId, document.LocalPath);
            LogTiming("TryResolveDocument", stopwatch, $"document='{document.LocalPath}', project='{session.Project.ProjectPath}', refreshed=true", 50);
            return true;
        }

        _logger.Write(CoreLogLevel.Error, $"Document '{document}' is not part of project '{session.Project.ProjectPath}'.");
        handle = null!;
        return false;
    }

    private bool TryRefreshSession(CvoloProjectSession session)
    {
        // A package-source session deliberately does not re-discover documents: its universe is the
        // extracted package, not the consuming project under the same path (see IsPackageSource).
        if (session.IsPackageSource)
            return false;

        lock (session.Gate)
        {
            var stopwatch = Stopwatch.StartNew();
            var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
            var overrides = new Dictionary<string, string>(comparer);
            foreach (DocumentSnapshot document in session.Current.Documents.Values)
                overrides[document.FilePath] = document.Text.ToString();

            session.AddDetachedOverlays(overrides);

            try
            {
                CvoloProject advanced = session.Project.Advance(overrides);
                session.Advance(advanced.InitialSnapshot, advanced);
                LogTiming("TryRefreshSession", stopwatch, $"project='{session.Project.ProjectPath}', overrides={overrides.Count}, documents={session.Current.Documents.Count}, generation={session.Generation}", 100);
                return true;
            }
            catch (Exception ex)
            {
                _logger.Write(CoreLogLevel.Debug, $"Project refresh for a newly added file failed: {ex.Message}");
                return false;
            }
        }
    }

    private static bool IsUnderProject(string projectPath, string filePath)
    {
        var root = Directory.Exists(projectPath) ? projectPath : Path.GetDirectoryName(projectPath);
        if (string.IsNullOrEmpty(root))
            return false;

        var fullRoot = Path.GetFullPath(root);
        var fullFile = Path.GetFullPath(filePath);
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (fullFile.Equals(fullRoot, comparison))
            return true;

        var prefix = fullRoot.EndsWith(Path.DirectorySeparatorChar) ? fullRoot : fullRoot + Path.DirectorySeparatorChar;
        return fullFile.StartsWith(prefix, comparison);
    }

    public BackendSnapshot UpdateDocument(BackendProject project, BackendDocumentHandle handle, string text)
    {
        var stopwatch = Stopwatch.StartNew();
        var session = (CvoloProjectSession)project;
        var document = (CvoloDocumentHandle)handle;

        lock (session.Gate)
        {
            var (snapshot, generation) = StageDocumentUpdate(project, handle, text);
            CommitDocumentUpdate(project, handle, snapshot, generation);
            LogTiming("UpdateDocument", stopwatch, $"project='{session.Project.ProjectPath}', documentId={document.DocumentId}, textLength={text.Length}, generation={session.Generation}", 50);
            return snapshot;
        }
    }

    public (BackendSnapshot snapshot, long proposedGeneration) StageDocumentUpdate(BackendProject project, BackendDocumentHandle handle, string text)
    {
        var stopwatch = Stopwatch.StartNew();
        var session = (CvoloProjectSession)project;
        var document = (CvoloDocumentHandle)handle;

        lock (session.Gate)
        {
            long proposed = session.Generation + 1;
            var (next, advancedProject) = ComputeSnapshot(session, document.DocumentId, text);
            LogTiming("StageDocumentUpdate", stopwatch, $"project='{session.Project.ProjectPath}', documentId={document.DocumentId}, textLength={text.Length}, proposed={proposed}", 50);
            string path = session.Current.TryGetDocument(document.DocumentId, out DocumentSnapshot? current)
                ? current.FilePath
                : document.FilePath ?? throw new InvalidOperationException("The document has no source path.");
            return (new ToolingBackendSnapshot(next, proposed, advancedProject, editorOverlay: (path, text)), proposed);
        }
    }

    public bool CommitDocumentUpdate(BackendProject project, BackendDocumentHandle handle, BackendSnapshot snapshot, long generationCommitted)
    {
        var stopwatch = Stopwatch.StartNew();
        var session = (CvoloProjectSession)project;
        var document = (CvoloDocumentHandle)handle;
        var toolingSnapshot = (ToolingBackendSnapshot)snapshot;

        lock (session.Gate)
        {
            if (generationCommitted != toolingSnapshot.Generation || generationCommitted != session.Generation + 1)
            {
                // A staged update is valid only for the generation it was computed from.
                LogTiming("CommitDocumentUpdate(stale)", stopwatch, $"project='{session.Project.ProjectPath}', documentId={document.DocumentId}, committed={generationCommitted}, current={session.Generation}", 50);
                return false;
            }

            if (toolingSnapshot.ClearsEditorOverlay)
                session.RemoveEditorOverlay(document.DocumentId);

            if (toolingSnapshot.RestoredBaseline is { } baseline)
                session.SetDiskBaseline(document.DocumentId, baseline);

            if (toolingSnapshot.EditorOverlay is { } overlay)
                session.SetEditorOverlay(document.DocumentId, overlay.Path, overlay.Text);

            session.CommitStaged(toolingSnapshot.Snapshot, generationCommitted, toolingSnapshot.AdvancedProject);
            LogTiming("CommitDocumentUpdate", stopwatch, $"project='{session.Project.ProjectPath}', documentId={document.DocumentId}, generation={generationCommitted}", 50);
            return true;
        }
    }

    public BackendSnapshot RestoreBaseline(BackendProject project, BackendDocumentHandle handle)
    {
        var session = (CvoloProjectSession)project;
        var document = (CvoloDocumentHandle)handle;

        lock (session.Gate)
        {
            var (snapshot, generation) = StageBaselineRestore(project, handle);
            CommitDocumentUpdate(project, handle, snapshot, generation);
            return snapshot;
        }
    }

    /// <summary>
    /// Reads the latest disk baseline and prepares removal of the overlay. A document
    /// removed from the current closure has no overlay left to restore.
    /// </summary>
    public (BackendSnapshot snapshot, long proposedGeneration) StageBaselineRestore(BackendProject project, BackendDocumentHandle handle)
    {
        var session = (CvoloProjectSession)project;
        var document = (CvoloDocumentHandle)handle;

        lock (session.Gate)
        {
            long proposed = session.Generation + 1;
            if (!session.Current.TryGetDocument(document.DocumentId, out _))
                return (new ToolingBackendSnapshot(session.Current, proposed, clearsEditorOverlay: true), proposed);

            SourceText baseline = session.ReadDiskBaseline(document.DocumentId);
            var (next, advancedProject) = ComputeSnapshot(session, document.DocumentId, baseline.ToString());
            return (new ToolingBackendSnapshot(next, proposed, advancedProject, baseline, clearsEditorOverlay: true), proposed);
        }
    }

    /// <summary>
    /// Computes the next snapshot and any replacement project without publishing either to the session.
    /// </summary>
    private (ProjectSnapshot Snapshot, CvoloProject? AdvancedProject) ComputeSnapshot(CvoloProjectSession session, DocumentId documentId, string text)
    {
        if (!session.Current.TryGetDocument(documentId, out DocumentSnapshot? edited))
            return (session.Current, null);

        // WithDocument is the cheap per-keystroke path: keep all overlays and reuse
        // the existing project universe. Imports are an exception because they can
        // grow or shrink the library source closure.
        if (!session.IsPackageSource && ImportsChanged(edited.Text.ToString(), text))
            return ComputeImportClosure(session, documentId, edited.FilePath, text);

        return (session.Current.WithDocument(documentId, SourceText.From(text)), null);
    }

    private (ProjectSnapshot Snapshot, CvoloProject? AdvancedProject) ComputeImportClosure(CvoloProjectSession session, DocumentId documentId, string filePath, string text)
    {
        var stopwatch = Stopwatch.StartNew();
        var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var overrides = new Dictionary<string, string>(comparer);
        foreach (DocumentSnapshot document in session.Current.Documents.Values)
            overrides[document.FilePath] = document.Text.ToString();

        session.AddDetachedOverlays(overrides);
        overrides[filePath] = text;

        // The pinned Tooling 0.0.21.2 capture builder does not preserve library paths
        // or the historical document ID map. Advance retains both and builds an owned snapshot.
        // Revisit capture integration when Tooling can preserve the complete project state.
        try
        {
            CvoloProject advanced = session.Project.Advance(overrides);
            LogTiming("ComputeImportClosure", stopwatch, $"file='{filePath}', overrides={overrides.Count}, documents={advanced.InitialSnapshot.Documents.Count}", 100);
            return (advanced.InitialSnapshot, advanced);
        }
        catch (Exception ex)
        {
            _logger.Write(CoreLogLevel.Warning, $"Import closure refresh failed for '{filePath}': {ex.Message}");
            return (session.Current.WithDocument(documentId, SourceText.From(text)), null);
        }
    }

    private static bool ImportsChanged(string before, string after)
    {
        static string[] Extract(string source) => System.Text.RegularExpressions.Regex
            .Matches(source, @"(?m)^[ \t]*using[ \t]+[^;\r\n]*(?:;|$)")
            .Select(match => match.Value.Trim())
            .OrderBy(value => value, StringComparer.Ordinal)
            .ToArray();

        return !Extract(before).SequenceEqual(Extract(after), StringComparer.Ordinal);
    }

    public BackendSnapshot CaptureCurrentSnapshot(BackendProject project)
    {
        var session = (CvoloProjectSession)project;
        var published = session.CapturePublished();
        return new ToolingBackendSnapshot(published.Snapshot, published.Generation, projectRoot: session.IsPackageSource ? null : published.Project.ProjectPath);
    }

    public bool IsDocumentSynchronized(BackendSnapshot snapshot, BackendDocumentHandle handle, string text)
    {
        var toolingSnapshot = ((ToolingBackendSnapshot)snapshot).Snapshot;
        var document = (CvoloDocumentHandle)handle;
        return toolingSnapshot.TryGetDocument(document.DocumentId, out DocumentSnapshot? source)
            && string.Equals(source.Text.ToString(), text, StringComparison.Ordinal);
    }

    public BackendSnapshot SynchronizeClosedDocuments(BackendProject project, IReadOnlyList<BackendDocumentHandle> openDocuments)
    {
        var session = (CvoloProjectSession)project;
        lock (session.Gate)
        {
            var baseline = CaptureCurrentSnapshot(project);
            var candidate = StageClosedDocumentSynchronization(project, baseline, openDocuments);
            if (!CommitClosedDocumentSynchronization(project, baseline, candidate, openDocuments, out var snapshot))
                throw new InvalidOperationException("Closed-document refresh lost its serialized base snapshot.");

            return snapshot;
        }
    }

    public bool CanRetryPackageAnalysis(BackendProject project)
    {
#if CVOLO_PARTIAL_PACKAGE_ANALYSIS
        var session = (CvoloProjectSession)project;
        return !session.IsPackageSource && session.Current.IsPartial;
#else
        return false;
#endif
    }

    public bool HasPackageLockChanged(BackendProject project)
    {
        if (!CanRetryPackageAnalysis(project))
            return false;

        var published = ((CvoloProjectSession)project).CapturePublished();
        string? fingerprint = ReadPackageLockFingerprint(published.Project.ProjectPath);
        return fingerprint is not null && !string.Equals(fingerprint, published.PackageLockFingerprint, StringComparison.Ordinal);
    }

    /// <summary>
    /// Reads only this project's lock. A missing or temporarily inaccessible
    /// file is not evidence of a new valid graph; a later check can retry.
    /// </summary>
    private static string? ReadPackageLockFingerprint(string root)
    {
        try
        {
            using var stream = new FileStream(Path.Combine(root, "cvolo.lock.json"), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(stream));
        }
        catch (IOException)
        {
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }
    }

    public bool CanRecoverPackageLock(BackendProject project, DocumentUri lockFile)
    {
        if (!CanRetryPackageAnalysis(project))
            return false;

        var session = (CvoloProjectSession)project;
        string root = session.Project.ProjectPath;
        return DocumentUriPathComparer.Instance.Equals(lockFile, DocumentUri.Create(Path.Combine(root, "cvolo.lock.json")));
    }

    public BackendSnapshot StagePackageLockRecovery(BackendProject project, BackendSnapshot baseline, IReadOnlyList<BackendDocumentHandle> openDocuments)
    {
        return StageProjectRefresh(project, baseline, openDocuments, recoverPackageLock: true);
    }

    public BackendSnapshot StageClosedDocumentSynchronization(BackendProject project, BackendSnapshot baseline, IReadOnlyList<BackendDocumentHandle> openDocuments)
    {
        return StageProjectRefresh(project, baseline, openDocuments, recoverPackageLock: false);
    }

    /// <summary>
    /// Rebuilds the universe only for changed closed sources or an explicit
    /// dependency recovery event. Advance does not perform network restore.
    /// </summary>
    private BackendSnapshot StageProjectRefresh(BackendProject project, BackendSnapshot baseline, IReadOnlyList<BackendDocumentHandle> openDocuments, bool recoverPackageLock)
    {
        var session = (CvoloProjectSession)project;
        var openIds = openDocuments
            .OfType<CvoloDocumentHandle>()
            .Select(handle => handle.DocumentId)
            .ToHashSet();

        lock (session.Gate)
        {
            if (!IsCurrentSnapshot(project, baseline))
                return baseline;

            ProjectSnapshot current = session.Current;
            var changes = new Dictionary<DocumentId, SourceText>();
            var diskBaselines = new Dictionary<DocumentId, SourceText>();

            foreach (DocumentId documentId in current.DocumentIds)
            {
                if (openIds.Contains(documentId))
                    continue;

                DocumentSnapshot document = current.GetDocument(documentId);
                if (!File.Exists(document.FilePath))
                    continue;

                string diskText;
                try
                {
                    diskText = File.ReadAllText(document.FilePath);
                }
                catch (IOException ex)
                {
                    _logger.Write(CoreLogLevel.Debug, $"Closed-document refresh skipped for '{document.FilePath}': {ex.Message}");
                    continue;
                }
                catch (UnauthorizedAccessException ex)
                {
                    _logger.Write(CoreLogLevel.Debug, $"Closed-document refresh skipped for '{document.FilePath}': {ex.Message}");
                    continue;
                }

                var source = SourceText.From(diskText);
                diskBaselines[documentId] = source;
                if (!string.Equals(document.Text.ToString(), diskText, StringComparison.Ordinal))
                    changes.Add(documentId, source);
            }

            if (changes.Count == 0 && !recoverPackageLock)
                return new ToolingBackendSnapshot(current, session.Generation, closedBaselines: diskBaselines);

            // A closed-file edit can change the resolved SDK closure just like an editor edit.
            // Ask Tooling to resolve the whole universe once, with every open overlay intact.
            // Extracted package-source sessions must remain in their own universe.
            if (!session.IsPackageSource)
            {
                var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
                var overrides = new Dictionary<string, string>(comparer);
                foreach (DocumentSnapshot document in current.Documents.Values)
                {
                    SourceText source = changes.TryGetValue(document.Id, out SourceText? updated) ? updated : document.Text;
                    overrides[document.FilePath] = source.ToString();
                }

                session.AddDetachedOverlays(overrides, openIds);

                try
                {
                    // Observe the lock before discovery, not after it: if it
                    // changes during Advance, reconciliation must see it again.
                    string? fingerprint = recoverPackageLock ? ReadPackageLockFingerprint(session.Project.ProjectPath) : null;
                    CvoloProject advanced = session.Project.Advance(overrides);
                    return new ToolingBackendSnapshot(advanced.InitialSnapshot, session.Generation + 1, advanced, closedBaselines: diskBaselines, packageLockFingerprint: fingerprint);
                }
                catch (Exception ex)
                {
                    _logger.Write(CoreLogLevel.Warning, $"Closed-document closure refresh failed for '{session.Project.ProjectPath}': {ex.Message}");
                }
            }

            // A transient invalid lock must not replace the existing partial
            // snapshot with a misleading complete one. A later event can retry.
            if (changes.Count == 0)
                return new ToolingBackendSnapshot(current, session.Generation, closedBaselines: diskBaselines);

            ProjectSnapshot next = current;
            foreach (var (documentId, source) in changes)
            {
                next = next.WithDocument(documentId, source);
            }

            return new ToolingBackendSnapshot(next, session.Generation + 1, closedBaselines: diskBaselines);
        }
    }

    public bool CommitClosedDocumentSynchronization(BackendProject project, BackendSnapshot baseline, BackendSnapshot candidate, IReadOnlyList<BackendDocumentHandle> openDocuments, out BackendSnapshot snapshot)
    {
        var session = (CvoloProjectSession)project;
        var staged = (ToolingBackendSnapshot)candidate;

        lock (session.Gate)
        {
            snapshot = baseline;
            if (!IsCurrentSnapshot(project, baseline))
                return false;

            if (staged.ClosedBaselines is not { } diskBaselines)
                return false;

            if (staged.Generation != session.Generation + 1
                && (staged.Generation != session.Generation || !ReferenceEquals(staged.Snapshot, session.Current)))
            {
                return false;
            }

            foreach (var (documentId, source) in diskBaselines)
                session.SetDiskBaseline(documentId, source);

            if (staged.Generation != session.Generation)
                session.CommitStaged(staged.Snapshot, staged.Generation, staged.AdvancedProject, staged.PackageLockFingerprint);

            snapshot = CaptureCurrentSnapshot(project);
            return true;
        }
    }

    public bool IsCurrentSnapshot(BackendProject project, BackendSnapshot snapshot)
    {
        var session = (CvoloProjectSession)project;
        var toolingSnapshot = (ToolingBackendSnapshot)snapshot;
        var published = session.CapturePublished();
        return published.Generation == toolingSnapshot.Generation && ReferenceEquals(published.Snapshot, toolingSnapshot.Snapshot);
    }

    public bool IsAnalysisReady(BackendProject project)
    {
        var session = (CvoloProjectSession)project;
        long generation = session.CapturePublished().Generation;
        return session.Analysis?.IsReady(generation) ?? true;
    }

    public BackendDiagnosticRun GetDiagnostics(BackendSnapshot snapshot, IReadOnlyList<BackendDocumentHandle> targets)
    {
        var stopwatch = Stopwatch.StartNew();
        var toolingSnapshot = ((ToolingBackendSnapshot)snapshot).Snapshot;
        var texts = new Dictionary<DocumentUri, string>();
        var diagnostics = new List<BackendDiagnostic>();

        foreach (BackendDocumentHandle handle in targets)
        {
            var documentStopwatch = Stopwatch.StartNew();
            var documentId = ((CvoloDocumentHandle)handle).DocumentId;
            // A target captured against an earlier snapshot can be gone by the time the run executes
            // (the document closed, or a session was rebuilt). One stale target must not fail the
            // whole diagnostic run, so it is skipped rather than dereferenced.
            if (!toolingSnapshot.TryGetDocument(documentId, out DocumentSnapshot? document))
            {
                _logger.Write(CoreLogLevel.Debug, "Skipped a diagnostic target that is not present in the captured snapshot.");
                continue;
            }

            DocumentUri documentUri = ToDocumentUri(document.FilePath);
            texts[documentUri] = document.Text.ToString();

            foreach (Diagnostic diagnostic in document.GetDiagnostics())
            {
                if (!TryMapLocation(toolingSnapshot, diagnostic.Location, texts, out BackendDiagnosticLocation? location))
                {
                    _logger.Write(CoreLogLevel.Warning, $"Skipping diagnostic '{diagnostic.Id}' with an unresolved primary location in '{document.FilePath}'.");
                    continue;
                }

                var related = new List<BackendDiagnosticLocation>(diagnostic.RelatedLocations.Count);
                foreach (DiagnosticLocation relatedLocation in diagnostic.RelatedLocations)
                {
                    if (TryMapLocation(toolingSnapshot, relatedLocation, texts, out BackendDiagnosticLocation? mapped))
                    {
                        related.Add(mapped);
                    }
                    else
                    {
                        _logger.Write(CoreLogLevel.Debug, $"Skipping unresolved related location of diagnostic '{diagnostic.Id}'.");
                    }
                }

                var severity = MapSeverity(diagnostic.Severity);
                var message = diagnostic.Message;
#if CVOLO_PARTIAL_PACKAGE_ANALYSIS
                if (diagnostic.IsProvisional)
                {
                    severity = BackendDiagnosticSeverity.Warning;
                    message = $"Provisional (partial semantic analysis): {message}";
                }
#endif
                diagnostics.Add(new BackendDiagnostic(
                    severity,
                    diagnostic.Id,
                    message,
                    location,
                    related));
            }

            LogTiming("GetDiagnostics(document)", documentStopwatch, $"file='{document.FilePath}', diagnosticsSoFar={diagnostics.Count}, textLength={document.Text.Length}", 50);
        }

        LogTiming("GetDiagnostics", stopwatch, $"targets={targets.Count}, texts={texts.Count}, diagnostics={diagnostics.Count}", 100);
        var run = new BackendDiagnosticRun(texts, diagnostics);
#if CVOLO_PARTIAL_PACKAGE_ANALYSIS
        if (toolingSnapshot.IsPartial)
        {
            DocumentUri? manifestUri = null;
            var projectRoot = ((ToolingBackendSnapshot)snapshot).ProjectRoot;
            if (projectRoot is not null && PackageDiagnosticLocation.TryRead(projectRoot, out var manifest))
            {
                manifestUri = manifest.Uri;
                texts[manifest.Uri] = manifest.Text;
                foreach (ToolingPackageFailure failure in toolingSnapshot.PackageFailures)
                {
                    diagnostics.Add(new BackendDiagnostic(
                        BackendDiagnosticSeverity.Error,
                        failure.Code ?? "package-dependency",
                        $"Partial semantic analysis: {failure.Message}",
                        new BackendDiagnosticLocation(manifest.Uri, manifest.FindPackage(failure.PackageId), null),
                        []));
                }
            }

            var reasons = toolingSnapshot.PackageFailures.Select(failure => failure.Message);
            return run with
            {
                ProjectDiagnosticDocument = manifestUri,
                PartialAnalysisMessage = "Cvolo project is using partial semantic analysis. Some packages are unavailable. "
                    + string.Join(" ", reasons),
            };
        }
#endif
        return run;
    }

    private static bool TryMapLocation(
        ProjectSnapshot snapshot,
        DiagnosticLocation location,
        Dictionary<DocumentUri, string> texts,
        [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out BackendDiagnosticLocation? mapped)
    {
        if (snapshot.TryGetDocument(location.DocumentId, out DocumentSnapshot? document)
            && DocumentUri.TryCreate(document.FilePath, out DocumentUri uri))
        {
            texts.TryAdd(uri, document.Text.ToString());
            mapped = new BackendDiagnosticLocation(
                uri,
                new CoreTextSpan(location.Span.Start, location.Span.Length),
                location.Message);
            return true;
        }

        mapped = null!;
        return false;
    }

    private static DocumentUri ToDocumentUri(string filePath)
    {
        return DocumentUri.TryCreate(filePath, out DocumentUri uri) ? uri : DocumentUri.Create(filePath);
    }

    private static BackendDiagnosticSeverity MapSeverity(DiagnosticSeverity severity)
    {
        return severity switch
        {
            DiagnosticSeverity.Error => BackendDiagnosticSeverity.Error,
            DiagnosticSeverity.Warning => BackendDiagnosticSeverity.Warning,
            DiagnosticSeverity.Info => BackendDiagnosticSeverity.Info,
            DiagnosticSeverity.Hint => BackendDiagnosticSeverity.Hint,
            _ => BackendDiagnosticSeverity.Warning,
        };
    }

    private CvoloProjectSession CreateSession(string semanticRoot, bool looseWorkspace)
    {
        var stopwatch = Stopwatch.StartNew();
        // The workspace builds the same semantic universe as the compiler (project sources,
        // standard library, ProjectReference sources and package/.cvlib API units).
        var workspace = CvoloWorkspace.Create();
        string? fingerprint = null;
#if CVOLO_PARTIAL_PACKAGE_ANALYSIS
        if (!looseWorkspace)
            fingerprint = ReadPackageLockFingerprint(semanticRoot);
#endif
        var project = looseWorkspace
            ? workspace.OpenProject(semanticRoot, _libraryPaths)
#if CVOLO_PARTIAL_PACKAGE_ANALYSIS
            : workspace.OpenProjectForAnalysis(semanticRoot);
#else
            : workspace.OpenProject(semanticRoot);
#endif
        _logger.Write(
            CoreLogLevel.Info,
            looseWorkspace
                ? $"Opened loose Cvolo workspace '{semanticRoot}' with {_libraryPaths.Count} configured library path(s)."
                : $"Opened Cvolo project '{semanticRoot}' from .cvlproj package/project metadata.");
        LogTiming("CreateSession", stopwatch, $"root='{semanticRoot}', loose={looseWorkspace}, documents={project.InitialSnapshot.Documents.Count}", 100);
        return new CvoloProjectSession(workspace, project, packageLockFingerprint: fingerprint)
        {
            Analysis = new GenerationAnalysisRegistry(_metrics),
        };
    }

    /// <summary>
    /// The most specific workspace folder containing the document wins. A
    /// document outside every folder falls back to the single fallback root
    /// (rootUri, then rootPath); only when neither exists is discovery
    /// unbounded.
    /// </summary>
    private string? SelectBoundary(string documentPath)
    {
        string? best = null;
        foreach (var folder in workspaceFolders)
        {
            if (folder is null || !IsContaining(folder, documentPath))
            {
                continue;
            }

            if (best is null || folder.Length > best.Length)
            {
                best = folder;
            }
        }

        return best ?? _fallbackRoot;
    }

    private static bool IsContaining(string root, string documentPath)
    {
        StringComparison comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var normalizedRoot = Path.TrimEndingDirectorySeparator(root);
        if (string.Equals(normalizedRoot, documentPath, comparison))
        {
            return true;
        }

        return documentPath.Length > normalizedRoot.Length
            && documentPath.StartsWith(normalizedRoot, comparison)
            && (documentPath[normalizedRoot.Length] == Path.DirectorySeparatorChar || documentPath[normalizedRoot.Length] == Path.AltDirectorySeparatorChar);
    }

    public BackendCompletionResult GetCompletions(BackendSnapshot snapshot, BackendDocumentHandle document, int position)
    {
        var stopwatch = Stopwatch.StartNew();
        var toolingSnapshot = ((ToolingBackendSnapshot)snapshot).Snapshot;
        var documentId = ((CvoloDocumentHandle)document).DocumentId;

        if (!toolingSnapshot.TryGetDocument(documentId, out DocumentSnapshot? toolingDocument))
        {
            // A document that is not part of the supplied snapshot is stale relative to it (a closed
            // file, or a rebuilt session), not an error. Answer with no items rather than failing the
            // request, so a stale handle never surfaces as a warning in the client log (§20).
            return new BackendCompletionResult(default, []);
        }

        int textLength = toolingDocument.Text.Length;
        if (position < 0 || position > textLength)
        {
            // Never clamp or invent a replacement span for an impossible offset.
            throw new ArgumentOutOfRangeException(
                nameof(position),
                position,
                "The completion position is outside the captured document text.");
        }

        CompletionResult result = toolingDocument.GetCompletions(position);
        LogTiming("GetCompletions", stopwatch, $"file='{toolingDocument.FilePath}', position={position}, candidates={result.Candidates.Count}, textLength={textLength}", 50);
        var toolingSpan = result.ReplacementRange;

        if (!IsValidReplacementSpan(toolingSpan.Start, toolingSpan.Length, position, textLength))
        {
            // Reject malformed Tooling output rather than repairing it: a bad
            // span must never become an unsafe TextEdit (§14, §17).
            throw new InvalidOperationException(
                $"The completion result returned an invalid replacement span " +
                $"(start={toolingSpan.Start}, length={toolingSpan.Length}) for position {position} over {textLength} code unit(s).");
        }

        var items = new List<BackendCompletionItem>(result.Candidates.Count);
        foreach (CompletionCandidate candidate in result.Candidates)
        {
            items.Add(new BackendCompletionItem(
                candidate.Label,
                candidate.PlainInsertText,
                MapCompletionKind(candidate.Kind),
                candidate.Detail,
                MapInsertionPlan(candidate.InsertionPlan),
                candidate.ItemId is { } itemId ? new CvoloCompletionResolveHandle(toolingSnapshot, itemId) : null,
                MapResolvableFields(candidate.ResolvableFields),
                CompletionFilterTextProperty?.GetValue(candidate) as string));
        }

        return new BackendCompletionResult(
            new CoreTextSpan(toolingSpan.Start, toolingSpan.Length),
            items);
    }

    private static BackendCompletionInsertionPlan? MapInsertionPlan(CompletionInsertionPlan? plan)
    {
        if (plan is null)
            return null;

        var segments = new List<BackendCompletionInsertSegment>(plan.SnippetSegments.Count);
        foreach (CompletionInsertSegment segment in plan.SnippetSegments)
        {
            switch (segment)
            {
                case CompletionLiteral literal:
                    segments.Add(new BackendCompletionLiteral(literal.Text));
                    break;
                case CompletionPlaceholder placeholder:
                    segments.Add(new BackendCompletionPlaceholder(placeholder.DefaultText));
                    break;
                case CompletionFinalCursor:
                    segments.Add(new BackendCompletionFinalCursor());
                    break;
                default:
                    throw new InvalidOperationException($"Unknown completion insertion segment '{segment.GetType().Name}'.");
            }
        }

        return new BackendCompletionInsertionPlan(segments);
    }

    private static BackendCompletionResolvableFields MapResolvableFields(CompletionResolvableFields fields)
    {
        var result = BackendCompletionResolvableFields.None;
        if (fields.HasFlag(CompletionResolvableFields.Detail))
            result |= BackendCompletionResolvableFields.Detail;
        if (fields.HasFlag(CompletionResolvableFields.Documentation))
            result |= BackendCompletionResolvableFields.Documentation;
        return result;
    }

    public BackendCompletionResolvedInfo? ResolveCompletion(BackendSnapshot snapshot, BackendCompletionResolveHandle handle)
    {
        var toolingSnapshot = ((ToolingBackendSnapshot)snapshot).Snapshot;
        if (handle is not CvoloCompletionResolveHandle completionHandle || !ReferenceEquals(completionHandle.Snapshot, toolingSnapshot))
        {
            // A foreign or mismatched completion handle must never resolve against the wrong
            // snapshot; return no result rather than an unrelated item (§28, §30).
            return null;
        }

        CompletionResolvedInfo? resolved = toolingSnapshot.ResolveCompletion(completionHandle.ItemId);
        if (resolved is null)
            return null;

        return new BackendCompletionResolvedInfo(resolved.Detail, resolved.Documentation);
    }

    public BackendSignatureHelpResult? GetSignatureHelp(BackendSnapshot snapshot, BackendDocumentHandle document, int position)
    {
        var stopwatch = Stopwatch.StartNew();
        var toolingSnapshot = ((ToolingBackendSnapshot)snapshot).Snapshot;
        var documentId = ((CvoloDocumentHandle)document).DocumentId;

        if (!toolingSnapshot.TryGetDocument(documentId, out DocumentSnapshot? toolingDocument))
            return null;

        if (position < 0 || position > toolingDocument.Text.Length)
            throw new ArgumentOutOfRangeException(nameof(position), position, "The signature-help position is outside the captured document text.");

        SignatureHelpInfo? result = toolingDocument.GetSignatureHelp(position);
        LogTiming("GetSignatureHelp", stopwatch, $"file='{toolingDocument.FilePath}', position={position}, signatures={result?.Signatures.Count ?? 0}, textLength={toolingDocument.Text.Length}", 50);
        if (result is null)
            return null;

        var signatures = result.Signatures
            .Select(signature => new BackendSignatureCandidate(
                signature.Label,
                signature.Documentation,
                signature.Parameters.Select(parameter => new BackendSignatureParameter(
                    new BackendSignatureLabelSpan(parameter.LabelSpan.Start, parameter.LabelSpan.Length),
                    parameter.Documentation)).ToArray(),
                signature.ActiveParameter))
            .ToArray();

        return new BackendSignatureHelpResult(signatures, result.ActiveSignature);
    }

    public BackendSymbolInfo? GetSymbolAtPosition(BackendSnapshot snapshot, BackendDocumentHandle document, int position)
    {
        var stopwatch = Stopwatch.StartNew();
        var toolingSnapshot = ((ToolingBackendSnapshot)snapshot).Snapshot;
        var documentId = ((CvoloDocumentHandle)document).DocumentId;

        if (!toolingSnapshot.TryGetDocument(documentId, out DocumentSnapshot? toolingDocument))
        {
            // A document that is not part of the supplied snapshot is stale relative to it, so the
            // symbol is simply not resolvable here; a null answer is the honest result (§23).
            return null;
        }

        if (position < 0 || position > toolingDocument.Text.Length)
        {
            throw new ArgumentOutOfRangeException(
                nameof(position),
                position,
                "The navigation position is outside the captured document text.");
        }

        SymbolLookupResult? result = toolingDocument.GetSymbolAtPosition(position);
        LogTiming("GetSymbolAtPosition", stopwatch, $"file='{toolingDocument.FilePath}', position={position}, found={result is not null}, kind={result?.Kind.ToString() ?? "none"}, name='{result?.Name ?? string.Empty}', textLength={toolingDocument.Text.Length}", 50);
        if (result is null)
        {
            return null;
        }

        return new BackendSymbolInfo(
            new CvoloSymbolHandle(toolingSnapshot, result.SymbolId),
            new CoreTextSpan(result.SubjectSpan.Start, result.SubjectSpan.Length),
            result.Name,
            MapSymbolKind(result.Kind),
            result.DisplayText,
            result.Documentation,
            MapNativeInterop(result.NativeInterop));
    }

    public BackendDefinitionResult GetDefinitions(BackendSnapshot snapshot, BackendSymbolHandle symbol)
    {
        var stopwatch = Stopwatch.StartNew();
        var toolingSnapshot = ((ToolingBackendSnapshot)snapshot).Snapshot;
        if (symbol is not CvoloSymbolHandle handle || !ReferenceEquals(handle.Snapshot, toolingSnapshot))
        {
            // A foreign or mismatched symbol handle must never resolve against the
            // wrong snapshot; return no result rather than an unrelated symbol (§15).
            LogTiming("GetDefinitions", stopwatch, "handle-mismatch, targets=0", 50);
            return EmptyDefinitions;
        }

        IReadOnlyList<SymbolDefinition> definitions = toolingSnapshot.GetDefinitions(handle.SymbolId);
        IReadOnlyList<PackageSourceDefinition> packageDefinitions = toolingSnapshot.GetPackageSourceDefinitions(handle.SymbolId);
        if (definitions.Count == 0 && packageDefinitions.Count == 0)
        {
            LogTiming("GetDefinitions", stopwatch, "no-targets, targets=0", 50);
            return EmptyDefinitions;
        }

        var texts = new Dictionary<DocumentUri, string>();
        var targets = new List<BackendDefinitionTarget>(definitions.Count + packageDefinitions.Count);
        foreach (SymbolDefinition definition in definitions)
        {
            if (!toolingSnapshot.TryGetDocument(definition.DocumentId, out DocumentSnapshot? targetDocument))
            {
                continue;
            }

            DocumentUri uri = ToDocumentUri(targetDocument.FilePath);
            texts.TryAdd(uri, targetDocument.Text.ToString());
            targets.Add(new BackendDefinitionTarget(
                uri,
                new CoreTextSpan(definition.Range.Start, definition.Range.Length),
                new CoreTextSpan(definition.SelectionSpan.Start, definition.SelectionSpan.Length)));
        }

        foreach (PackageSourceDefinition definition in packageDefinitions)
        {
            DocumentUri uri = ToDocumentUri(definition.FilePath);
            texts.TryAdd(uri, definition.Source);
            targets.Add(new BackendDefinitionTarget(
                uri,
                new CoreTextSpan(definition.Range.Start, definition.Range.Length),
                new CoreTextSpan(definition.SelectionSpan.Start, definition.SelectionSpan.Length)));
        }

        LogTiming("GetDefinitions", stopwatch, $"symbol='{handle.SymbolId}', sourceTargets={definitions.Count}, packageTargets={packageDefinitions.Count}, targets={targets.Count}, texts={texts.Count}", 50);
        return new BackendDefinitionResult(texts, targets);
    }

    public BackendReferenceResult GetReferences(BackendSnapshot snapshot, BackendSymbolHandle symbol, bool includeDeclaration)
    {
        var toolingSnapshot = ((ToolingBackendSnapshot)snapshot).Snapshot;
        if (symbol is not CvoloSymbolHandle handle || !ReferenceEquals(handle.Snapshot, toolingSnapshot))
            return new BackendReferenceResult(new Dictionary<DocumentUri, string>(), []);

        IReadOnlyList<SymbolReference> references = toolingSnapshot.GetReferences(handle.SymbolId, includeDeclaration);
        var texts = new Dictionary<DocumentUri, string>();
        var locations = new List<BackendReferenceLocation>(references.Count);
        foreach (SymbolReference reference in references)
        {
            if (!toolingSnapshot.TryGetDocument(reference.DocumentId, out DocumentSnapshot? targetDocument))
                continue;

            DocumentUri uri = ToDocumentUri(targetDocument.FilePath);
            texts.TryAdd(uri, targetDocument.Text.ToString());
            locations.Add(new BackendReferenceLocation(
                uri,
                new CoreTextSpan(reference.Span.Start, reference.Span.Length),
                reference.IsDeclaration));
        }

        return new BackendReferenceResult(texts, locations);
    }

    public BackendRenamePreparation? PrepareRename(BackendSnapshot snapshot, BackendDocumentHandle document, int position)
    {
        var toolingSnapshot = ((ToolingBackendSnapshot)snapshot).Snapshot;
        var documentId = ((CvoloDocumentHandle)document).DocumentId;
        if (!toolingSnapshot.TryGetDocument(documentId, out DocumentSnapshot? toolingDocument))
            return null;

        RenamePreparation? preparation = toolingDocument.PrepareRename(position);
        if (preparation is null)
            return null;

        return new BackendRenamePreparation(
            new CvoloSymbolHandle(toolingSnapshot, preparation.SymbolId),
            new CoreTextSpan(preparation.SubjectSpan.Start, preparation.SubjectSpan.Length),
            preparation.Placeholder);
    }

    public BackendRenameResult RenameSymbol(BackendSnapshot snapshot, BackendSymbolHandle symbol, string newName)
    {
        var toolingSnapshot = ((ToolingBackendSnapshot)snapshot).Snapshot;
        if (symbol is not CvoloSymbolHandle handle || !ReferenceEquals(handle.Snapshot, toolingSnapshot))
            return new BackendRenameFailure("The selected symbol does not belong to the captured project snapshot.");

        RenameResult result = toolingSnapshot.RenameSymbol(handle.SymbolId, newName);
        if (result is RenameFailure failure)
            return new BackendRenameFailure(failure.Message);

        var success = (RenameSuccess)result;
        var texts = new Dictionary<DocumentUri, string>();
        var edits = new List<BackendRenameEdit>(success.Edits.Count);
        foreach (RenameEdit edit in success.Edits)
        {
            if (!toolingSnapshot.TryGetDocument(edit.DocumentId, out DocumentSnapshot? targetDocument))
                return new BackendRenameFailure("Rename produced an edit outside the captured project snapshot.");

            DocumentUri uri = ToDocumentUri(targetDocument.FilePath);
            texts.TryAdd(uri, targetDocument.Text.ToString());
            edits.Add(new BackendRenameEdit(uri, new CoreTextSpan(edit.Span.Start, edit.Span.Length), edit.NewText));
        }

        return new BackendRenameSuccess(texts, edits);
    }

    public IReadOnlyList<BackendDocumentSymbol> GetDocumentSymbols(BackendSnapshot snapshot, BackendDocumentHandle document)
    {
        var toolingSnapshot = ((ToolingBackendSnapshot)snapshot).Snapshot;
        var documentId = ((CvoloDocumentHandle)document).DocumentId;

        if (!toolingSnapshot.TryGetDocument(documentId, out DocumentSnapshot? toolingDocument))
        {
            // A document missing from the supplied snapshot is stale, so it contributes no outline
            // rather than failing the request (§19.5's invalid-range spirit).
            return [];
        }

        IReadOnlyList<DocumentSymbolInfo> symbols = toolingDocument.GetDocumentSymbols();
        var mapped = new List<BackendDocumentSymbol>(symbols.Count);
        foreach (DocumentSymbolInfo symbol in symbols)
        {
            mapped.Add(MapDocumentSymbol(symbol));
        }

        return mapped;
    }

    private static BackendDocumentSymbol MapDocumentSymbol(DocumentSymbolInfo symbol)
    {
        var children = new List<BackendDocumentSymbol>(symbol.Children.Count);
        foreach (DocumentSymbolInfo child in symbol.Children)
        {
            children.Add(MapDocumentSymbol(child));
        }

        return new BackendDocumentSymbol(
            symbol.Name,
            symbol.Detail,
            MapSymbolKind(symbol.Kind),
            new CoreTextSpan(symbol.Range.Start, symbol.Range.Length),
            new CoreTextSpan(symbol.SelectionSpan.Start, symbol.SelectionSpan.Length),
            children);
    }

    public BackendSemanticTokenResult GetSemanticTokens(BackendSnapshot snapshot, BackendDocumentHandle document)
    {
        var stopwatch = Stopwatch.StartNew();
        var toolingSnapshot = ((ToolingBackendSnapshot)snapshot).Snapshot;
        var documentId = ((CvoloDocumentHandle)document).DocumentId;

        if (!toolingSnapshot.TryGetDocument(documentId, out DocumentSnapshot? toolingDocument))
            return new BackendSemanticTokenResult([]);

        IReadOnlyList<SemanticTokenInfo> tokens = toolingDocument.GetSemanticTokens();
        LogTiming("GetSemanticTokens", stopwatch, $"file='{toolingDocument.FilePath}', tokens={tokens.Count}, textLength={toolingDocument.Text.Length}", 50);
        var mapped = new List<BackendSemanticToken>(tokens.Count);
        foreach (SemanticTokenInfo token in tokens)
        {
            mapped.Add(new BackendSemanticToken(
                new CoreTextSpan(token.Span.Start, token.Span.Length),
                MapSymbolKind(token.Kind),
                MapTokenModifiers(token.Modifiers)));
        }

        return new BackendSemanticTokenResult(mapped);
    }

    public BackendCodeFixResult GetCodeFixes(BackendSnapshot snapshot, BackendDocumentHandle document, CoreTextSpan range)
    {
        var toolingSnapshot = ((ToolingBackendSnapshot)snapshot).Snapshot;
#if CVOLO_PARTIAL_PACKAGE_ANALYSIS
        if (toolingSnapshot.IsPartial)
            return new BackendCodeFixResult([]);
#endif
        var documentId = ((CvoloDocumentHandle)document).DocumentId;

        if (!toolingSnapshot.TryGetDocument(documentId, out DocumentSnapshot? toolingDocument))
            return new BackendCodeFixResult([]);

        IReadOnlyList<CodeFixInfo> fixes = toolingSnapshot.GetCodeFixes(
            documentId,
            new ToolingTextSpan(range.Start, range.Length));

        var texts = new Dictionary<DocumentUri, string>();
        DocumentUri documentUri = ToDocumentUri(toolingDocument.FilePath);
        texts[documentUri] = toolingDocument.Text.ToString();

        var infos = new List<BackendCodeFixInfo>(fixes.Count);
        foreach (CodeFixInfo fix in fixes)
        {
            var diagnostics = new List<BackendDiagnostic>(fix.Diagnostics.Count);
            foreach (Diagnostic diagnostic in fix.Diagnostics)
            {
                if (!TryMapLocation(toolingSnapshot, diagnostic.Location, texts, out BackendDiagnosticLocation? location))
                {
                    continue;
                }

                var related = new List<BackendDiagnosticLocation>(diagnostic.RelatedLocations.Count);
                foreach (DiagnosticLocation relatedLocation in diagnostic.RelatedLocations)
                {
                    if (TryMapLocation(toolingSnapshot, relatedLocation, texts, out BackendDiagnosticLocation? mapped))
                        related.Add(mapped);
                }

                diagnostics.Add(new BackendDiagnostic(
                    MapSeverity(diagnostic.Severity),
                    diagnostic.Id,
                    diagnostic.Message,
                    location,
                    related));
            }

            if (diagnostics.Count == 0)
                continue;

            infos.Add(new BackendCodeFixInfo(
                new CvoloCodeFixHandle(toolingSnapshot, fix.Id),
                fix.Title,
                diagnostics));
        }

        return new BackendCodeFixResult(infos);
    }

    public BackendCodeFixResolution ResolveCodeFix(BackendSnapshot snapshot, BackendCodeFixHandle fix)
    {
        var toolingSnapshot = ((ToolingBackendSnapshot)snapshot).Snapshot;
#if CVOLO_PARTIAL_PACKAGE_ANALYSIS
        if (toolingSnapshot.IsPartial)
            return new BackendCodeFixFailure("Code fixes require a complete package dependency graph. Resolve the project package errors first.");
#endif
        if (fix is not CvoloCodeFixHandle handle || !ReferenceEquals(handle.Snapshot, toolingSnapshot))
            return new BackendCodeFixFailure("The code fix is not available for this project state.");

        CodeFixResolution resolution = toolingSnapshot.ResolveCodeFix(handle.FixId);
        if (resolution is not CodeFixSuccess success)
            return new BackendCodeFixFailure(resolution is CodeFixFailure failure ? failure.Message : "The code fix could not be resolved.");

        var texts = new Dictionary<DocumentUri, string>();
        var edits = new List<BackendCodeFixEdit>(success.Edits.Count);
        foreach (CodeFixEdit edit in success.Edits)
        {
            if (!toolingSnapshot.TryGetDocument(edit.Document, out DocumentSnapshot? editDocument))
                return new BackendCodeFixFailure("The code fix targets a document outside the project state.");

            DocumentUri uri = ToDocumentUri(editDocument.FilePath);
            texts.TryAdd(uri, editDocument.Text.ToString());
            edits.Add(new BackendCodeFixEdit(
                uri,
                new CoreTextSpan(edit.Span.Start, edit.Span.Length),
                edit.NewText));
        }

        return new BackendCodeFixSuccess(texts, edits);
    }

    // The pinned Tooling 0.0.21.1 predates these optional compiler API additions.
    // Discover them from the loaded assembly so stable releases still build, while
    // newer Tooling can pass through the compiler's exact completion and token facts.
    private static readonly System.Reflection.PropertyInfo? CompletionFilterTextProperty =
        typeof(CompletionCandidate).GetProperty("FilterText", typeof(string));

    private static readonly SemanticTokenModifiers ToolingConstantModifier =
        Enum.TryParse<SemanticTokenModifiers>("Constant", out var constant)
            ? constant
            : SemanticTokenModifiers.None;

    private static readonly SemanticTokenModifiers ToolingExternFunctionModifier =
        Enum.TryParse<SemanticTokenModifiers>("ExternFunction", out var externFunction)
            ? externFunction
            : SemanticTokenModifiers.None;

    private static BackendSemanticTokenModifiers MapTokenModifiers(SemanticTokenModifiers modifiers)
    {
        var result = BackendSemanticTokenModifiers.None;
        if (modifiers.HasFlag(SemanticTokenModifiers.Declaration))
            result |= BackendSemanticTokenModifiers.Declaration;
        if (modifiers.HasFlag(SemanticTokenModifiers.Readonly))
            result |= BackendSemanticTokenModifiers.Readonly;
        if (modifiers.HasFlag(SemanticTokenModifiers.Static))
            result |= BackendSemanticTokenModifiers.Static;
        if (ToolingConstantModifier != SemanticTokenModifiers.None && modifiers.HasFlag(ToolingConstantModifier))
            result |= BackendSemanticTokenModifiers.Constant;
        if (ToolingExternFunctionModifier != SemanticTokenModifiers.None && modifiers.HasFlag(ToolingExternFunctionModifier))
            result |= BackendSemanticTokenModifiers.ExternFunction;
        return result;
    }

    private static readonly BackendDefinitionResult EmptyDefinitions =
        new(new Dictionary<DocumentUri, string>(), []);

    private static BackendNativeInteropMetadata? MapNativeInterop(NativeInteropMetadata? metadata)
    {
        if (metadata is null || metadata.Kind == NativeInteropKind.None)
            return null;

        var kind = metadata.Kind switch
        {
            NativeInteropKind.NativeDelegate => BackendNativeInteropKind.NativeDelegate,
            NativeInteropKind.RawUnion => BackendNativeInteropKind.RawUnion,
            NativeInteropKind.ForeignGlobal => BackendNativeInteropKind.ForeignGlobal,
            _ => throw new ArgumentOutOfRangeException(nameof(metadata), metadata.Kind, "Unknown native interop kind."),
        };

        return new BackendNativeInteropMetadata(
            kind,
            metadata.CallingConvention,
            metadata.ImportName,
            metadata.LibraryName,
            metadata.WinPath,
            metadata.LinuxPath,
            metadata.MacPath);
    }

    private static BackendSymbolKind MapSymbolKind(ToolingSymbolKind kind)
    {
        return kind switch
        {
            ToolingSymbolKind.Namespace => BackendSymbolKind.Namespace,
            ToolingSymbolKind.Module => BackendSymbolKind.Module,
            ToolingSymbolKind.Struct => BackendSymbolKind.Struct,
            ToolingSymbolKind.Union => BackendSymbolKind.Union,
            ToolingSymbolKind.Enum => BackendSymbolKind.Enum,
            ToolingSymbolKind.EnumMember => BackendSymbolKind.EnumMember,
            ToolingSymbolKind.Interface => BackendSymbolKind.Interface,
            ToolingSymbolKind.Protocol => BackendSymbolKind.Protocol,
            ToolingSymbolKind.Delegate => BackendSymbolKind.Delegate,
            ToolingSymbolKind.TypeAlias => BackendSymbolKind.TypeAlias,
            ToolingSymbolKind.TypeParameter => BackendSymbolKind.TypeParameter,
            ToolingSymbolKind.Function => BackendSymbolKind.Function,
            ToolingSymbolKind.Method => BackendSymbolKind.Method,
            ToolingSymbolKind.ExtensionMethod => BackendSymbolKind.ExtensionMethod,
            ToolingSymbolKind.AssociatedFunction => BackendSymbolKind.AssociatedFunction,
            ToolingSymbolKind.Constructor => BackendSymbolKind.Constructor,
            ToolingSymbolKind.Destructor => BackendSymbolKind.Destructor,
            ToolingSymbolKind.Field => BackendSymbolKind.Field,
            ToolingSymbolKind.Parameter => BackendSymbolKind.Parameter,
            ToolingSymbolKind.Local => BackendSymbolKind.Local,
            ToolingSymbolKind.Global => BackendSymbolKind.Global,
            ToolingSymbolKind.Constant => BackendSymbolKind.Constant,
            ToolingSymbolKind.Operator => BackendSymbolKind.Operator,
            ToolingSymbolKind.OtherType => BackendSymbolKind.OtherType,
            ToolingSymbolKind.Keyword => BackendSymbolKind.Keyword,
            _ => BackendSymbolKind.Unknown,
        };
    }

    /// <summary>
    /// Validates a Tooling replacement span against the captured text and cursor:
    /// it must be non-negative, lie within the text, and contain the request
    /// offset (<c>Start &lt;= position &lt;= End</c>, §17). Exposed internally so
    /// malformed spans can be covered deterministically without faking Tooling.
    /// </summary>
    internal static bool IsValidReplacementSpan(int start, int length, int position, int textLength)
    {
        return start >= 0
            && length >= 0
            && start + length <= textLength
            && start <= position
            && position <= start + length;
    }

    private static BackendCompletionKind MapCompletionKind(CompletionKind kind)
    {
        return kind switch
        {
            CompletionKind.Local => BackendCompletionKind.Local,
            CompletionKind.Parameter => BackendCompletionKind.Parameter,
            CompletionKind.Global => BackendCompletionKind.Global,
            CompletionKind.Function => BackendCompletionKind.Function,
            CompletionKind.Method => BackendCompletionKind.Method,
            CompletionKind.Type => BackendCompletionKind.Type,
            CompletionKind.Namespace => BackendCompletionKind.Namespace,
            CompletionKind.StructField => BackendCompletionKind.StructField,
            CompletionKind.UnionVariant => BackendCompletionKind.UnionVariant,
            CompletionKind.EnumVariant => BackendCompletionKind.EnumMember,
            CompletionKind.EnumMetadata => BackendCompletionKind.EnumMetadata,
            CompletionKind.ArrayLength => BackendCompletionKind.ArrayLength,
            CompletionKind.Keyword => BackendCompletionKind.Keyword,
            _ => BackendCompletionKind.OtherType,
        };
    }
}

/// <summary>
/// One live project session: a Cvolo project plus its current immutable snapshot
/// and the adapter-owned generation that identifies snapshot advancements. The
/// generation is language-server-internal and never added to the tooling.
/// </summary>
internal sealed class CvoloProjectSession : BackendProject
{
    private readonly Dictionary<DocumentId, SourceText> _diskBaselines;
    private readonly Dictionary<DocumentId, (string Path, string Text)> _editorOverlays = new();
    private PublishedState _published;

    /// <summary>
    /// Immutable publication unit. Readers must capture this reference once when
    /// they need more than one of the project, snapshot and generation values.
    /// </summary>
    internal sealed record PublishedState(CvoloProject Project, ProjectSnapshot Snapshot, long Generation, string? PackageLockFingerprint);

    public CvoloProjectSession(CvoloWorkspace workspace, CvoloProject project, bool isPackageSource = false, string? packageLockFingerprint = null)
    {
        Workspace = workspace;
        IsPackageSource = isPackageSource;
        _published = new PublishedState(project, project.InitialSnapshot, 0, packageLockFingerprint);
        _diskBaselines = project.InitialSnapshot.Documents
            .ToDictionary(pair => pair.Key, pair => pair.Value.Text);
    }

    public CvoloWorkspace Workspace { get; }

    /// <summary>
    /// True when this session was opened over an extracted package's own sources rather than the
    /// consuming project. Such a session must never re-discover from the project path: the text it
    /// serves is the package's, and advancing through <see cref="CvoloProject.Advance"/> would
    /// replace its documents with the consuming project's and drop every open package file.
    /// </summary>
    public bool IsPackageSource { get; }

    public CvoloProject Project => CapturePublished().Project;

    public ProjectSnapshot Baseline => Project.InitialSnapshot;

    public ProjectSnapshot Current => CapturePublished().Snapshot;

    public long Generation => CapturePublished().Generation;

    /// <summary>
    /// Returns the last committed immutable state without waiting for compiler
    /// work under Gate. A staged candidate is not visible until publication.
    /// </summary>
    public PublishedState CapturePublished()
    {
        return Volatile.Read(ref _published);
    }

    public SourceText ReadDiskBaseline(DocumentId documentId)
    {
        DocumentSnapshot document = Current.GetDocument(documentId);
        if (File.Exists(document.FilePath))
        {
            try
            {
                return SourceText.From(File.ReadAllText(document.FilePath));
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }

        return _diskBaselines.TryGetValue(documentId, out SourceText? baseline)
            ? baseline
            : Project.InitialSnapshot.GetDocument(documentId).Text;
    }

    public void SetDiskBaseline(DocumentId documentId, SourceText source)
    {
        _diskBaselines[documentId] = source;
    }

    /// <summary>
    /// Tracks committed editor text independently of snapshot membership. Callers hold Gate.
    /// </summary>
    public void SetEditorOverlay(DocumentId documentId, string path, string text)
    {
        _editorOverlays[documentId] = (path, text);
    }

    public void RemoveEditorOverlay(DocumentId documentId)
    {
        _editorOverlays.Remove(documentId);
    }

    /// <summary>
    /// Supplies overlays for open documents that left the closure. Tooling still decides which
    /// documents belong to the next universe; an override does not force membership.
    /// </summary>
    public void AddDetachedOverlays(Dictionary<string, string> overrides, IReadOnlySet<DocumentId>? openIds = null)
    {
        foreach (var (documentId, overlay) in _editorOverlays)
        {
            if (Current.Documents.ContainsKey(documentId) || (openIds is not null && !openIds.Contains(documentId)))
                continue;

            overrides[overlay.Path] = overlay.Text;
        }
    }

    /// <summary>
    /// Serializes advancement of <see cref="Current"/> for this project.
    /// </summary>
    public object Gate { get; } = new();

    /// <summary>
    /// Optional background generation-analysis registry. When present, every
    /// committed advance requests a single-flight full analysis of the newest
    /// generation (migration stage S4).
    /// </summary>
    public GenerationAnalysisRegistry? Analysis { get; init; }

    /// <summary>
    /// Publishes <paramref name="snapshot"/> as the new current snapshot and
    /// increments the generation. Callers must hold <see cref="Gate"/>.
    /// </summary>
    public void Advance(ProjectSnapshot snapshot, CvoloProject? project = null)
    {
        CommitStaged(snapshot, Generation + 1, project);
    }

    /// <summary>
    /// Commits a staged snapshot at the specified generation without incrementing.
    /// Callers must hold <see cref="Gate"/>.
    /// </summary>
    public void CommitStaged(ProjectSnapshot snapshot, long generation, CvoloProject? project = null, string? packageLockFingerprint = null)
    {
        var previous = CapturePublished();
        Volatile.Write(ref _published, new PublishedState(project ?? previous.Project, snapshot, generation, packageLockFingerprint ?? previous.PackageLockFingerprint));
        Analysis?.Request(snapshot, generation);
    }
}

/// <summary>
/// Opaque document handle backed by the tooling's session-local DocumentId.
/// </summary>
internal sealed class CvoloDocumentHandle(DocumentId documentId, string? filePath = null) : BackendDocumentHandle
{
    public DocumentId DocumentId { get; } = documentId;

    public string? FilePath { get; } = filePath;
}

internal sealed class ToolingBackendSnapshot(ProjectSnapshot snapshot, long generation, CvoloProject? advancedProject = null, SourceText? restoredBaseline = null, (string Path, string Text)? editorOverlay = null, bool clearsEditorOverlay = false, IReadOnlyDictionary<DocumentId, SourceText>? closedBaselines = null, string? packageLockFingerprint = null, string? projectRoot = null) : BackendSnapshot
{
    public ProjectSnapshot Snapshot { get; } = snapshot;

    public string? ProjectRoot { get; } = projectRoot;

    public long Generation { get; } = generation;

    /// <summary>
    /// The replacement semantic universe, if any, to publish only when the staged generation commits.
    /// </summary>
    public CvoloProject? AdvancedProject { get; } = advancedProject;

    /// <summary>
    /// The disk baseline observed during staging, recorded only if the close commits.
    /// </summary>
    public SourceText? RestoredBaseline { get; } = restoredBaseline;

    public (string Path, string Text)? EditorOverlay { get; } = editorOverlay;

    public bool ClearsEditorOverlay { get; } = clearsEditorOverlay;

    /// <summary>
    /// Disk observations from a staged closed-file refresh, applied only on commit.
    /// </summary>
    public IReadOnlyDictionary<DocumentId, SourceText>? ClosedBaselines { get; } = closedBaselines;

    /// <summary>
    /// Lock content observed before this dependency refresh. Becomes the
    /// reconciliation baseline only when the staged generation commits.
    /// </summary>
    public string? PackageLockFingerprint { get; } = packageLockFingerprint;
}

/// <summary>
/// Opaque symbol handle backed by the tooling's snapshot-scoped SymbolId plus the
/// tooling snapshot it was resolved from, so a handle can never resolve against a
/// different snapshot.
/// </summary>
internal sealed class CvoloSymbolHandle(ProjectSnapshot snapshot, SymbolId symbolId) : BackendSymbolHandle
{
    public ProjectSnapshot Snapshot { get; } = snapshot;

    public SymbolId SymbolId { get; } = symbolId;
}

/// <summary>
/// Opaque completion-resolve handle backed by the tooling's snapshot-scoped CompletionItemId
/// plus the tooling snapshot it was minted from, so a handle can never resolve against a
/// different snapshot.
/// </summary>
internal sealed class CvoloCompletionResolveHandle(ProjectSnapshot snapshot, CompletionItemId itemId) : BackendCompletionResolveHandle
{
    public ProjectSnapshot Snapshot { get; } = snapshot;

    public CompletionItemId ItemId { get; } = itemId;
}

/// <summary>
/// Opaque code-fix handle backed by the tooling's snapshot-scoped CodeFixId plus the tooling
/// snapshot it was minted from, so a handle can never resolve against a different snapshot.
/// </summary>
internal sealed class CvoloCodeFixHandle(ProjectSnapshot snapshot, CodeFixId fixId) : BackendCodeFixHandle
{
    public ProjectSnapshot Snapshot { get; } = snapshot;

    public CodeFixId FixId { get; } = fixId;
}
