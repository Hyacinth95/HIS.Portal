using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;

namespace HIS.Portal.Gates;

/// <summary>
/// G2/G3 inspect compiled metadata only. The gate never loads or executes an assembly.
/// A DLL is skipped only when it is a valid PE image with no CLR metadata (a legal native
/// library). Empty directories, corrupt PE/CLR metadata, locked/unreadable DLLs and missing
/// expected production assemblies are failures.
/// </summary>
public static class MetadataGate
{
    private static readonly string[] ExpectedProductionAssemblies =
    [
        "HIS.Portal.Host",
        "HIS.Portal.SDK",
        "HIS.Portal.SDK.Packaging",
        "HIS.Portal.UI.Avalonia",
        "HIS.Portal.State",
        "HIS.Portal.Packaging",
        "HIS.Portal.Updater",
        "HIS.Portal.Runtime",
    ];

    private static readonly string[] ForbiddenNamespacePrefixes =
    [
        "HIS.Portal.Modules",
        "HIS.Portal.App",
        "HIS.Portal.Fixtures",
        "HIS.Plugins",
        "HIS.Portal.Contracts",
    ];

    private static readonly string[] ForbiddenAssemblyPrefixes =
    [
        "HIS.Portal.App",
        "HIS.Portal.Tests",
        "HIS.Portal.Fixtures",
        "HIS.Portal.Modules",
        "HIS.Plugins.",
        "HIS.Portal.Gates",
        "Oracle.",
        "Oracle.ManagedDataAccess",
        "Npgsql",
        "Microsoft.Data.SqlClient",
        "System.Data.SqlClient",
        "Microsoft.EntityFrameworkCore",
        "EntityFramework",
    ];

    private static readonly HashSet<string> ForbiddenTypeNames = new(StringComparer.Ordinal)
    {
        "IVisitRepository",
        "VisitRecord",
        "PageKind",
        "DemoModuleFactory",
        "IModuleFactory",
        "IPageModule",
        "DemoVisitRepository",
        "VisitListViewModel",
        "VisitDetailViewModel",
        "HomeViewModel",
        "NavigationCatalog",
    };

    private static readonly HashSet<string> G3TypeNames = new(StringComparer.Ordinal)
    {
        "IVisitRepository",
        "VisitRecord",
        "PageKind",
        "DemoModuleFactory",
    };

    public static GateReport RunG2(GateContext context) =>
        Run(context, "G2", null, g3: false);

    public static GateReport RunG3(GateContext context) =>
        Run(context, "G3", G3TypeNames, g3: true);

    private static GateReport Run(
        GateContext context,
        string gate,
        IReadOnlySet<string>? typeNameFilter,
        bool g3)
    {
        var findings = new List<GateFinding>();
        var notes = new List<string>();
        var directory = context.Assemblies ?? context.Publish;
        if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory))
        {
            findings.Add(new GateFinding("AssembliesMissing", $"No assembly directory: {directory}"));
            return GateOutput.Report(gate, context, findings, notes);
        }

        var files = Directory.EnumerateFiles(directory, "*.dll", SearchOption.AllDirectories)
            .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (files.Length == 0)
        {
            findings.Add(new GateFinding("NoAssemblies", $"No DLL files under {directory}."));
            return GateOutput.Report(gate, context, findings, notes);
        }

        var scanned = 0;
        var natives = 0;
        var unreadable = 0;
        var presentAssemblies = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var file in files)
        {
            AssemblyMetadata? metadata;
            try
            {
                metadata = ReadMetadata(file);
            }
            catch (BadImageFormatException ex)
            {
                findings.Add(new GateFinding(
                    "CorruptPeImage",
                    $"{file}: {ex.GetBaseException().Message}"));
                continue;
            }
            catch (Exception ex)
            {
                unreadable++;
                findings.Add(new GateFinding(
                    "UnreadableAssembly",
                    $"{file}: {ex.GetBaseException().Message}"));
                continue;
            }

            if (metadata is null)
            {
                // PEReader accepted the image and HasMetadata was false: a legal native DLL.
                natives++;
                continue;
            }

            scanned++;
            presentAssemblies.Add(metadata.Name);
            if (IsForbiddenAssemblyName(metadata.Name))
                findings.Add(new GateFinding("ForbiddenAssembly", metadata.Path));

            if (!g3)
            {
                foreach (var reference in metadata.AssemblyReferences)
                {
                    if (IsForbiddenAssemblyName(reference))
                        findings.Add(new GateFinding("ForbiddenAssemblyReference", $"{metadata.Path} -> {reference}"));
                }
            }

            foreach (var typeName in metadata.TypeNames)
            {
                var simpleName = typeName.Split('.').Last();
                var forbiddenNamespace = ForbiddenNamespacePrefixes.Any(prefix =>
                    typeName.StartsWith(prefix + ".", StringComparison.Ordinal)
                    || typeName.Equals(prefix, StringComparison.Ordinal));

                var forbiddenName = typeNameFilter is not null
                    ? typeNameFilter.Contains(simpleName)
                    : ForbiddenTypeNames.Contains(simpleName);

                if (forbiddenNamespace || forbiddenName)
                    findings.Add(new GateFinding("ForbiddenBusinessType", $"{metadata.Path} -> {typeName}"));
            }
        }

        foreach (var expected in ExpectedProductionAssemblies)
        {
            if (!presentAssemblies.Contains(expected))
                findings.Add(new GateFinding(
                    "ExpectedProductionAssemblyMissing",
                    $"{expected} was not found among managed assemblies in {directory}."));
        }

        notes.Add(
            $"scannedManaged={scanned}; legalNativeSkipped={natives}; unreadable={unreadable}; directory={directory}");
        return GateOutput.Report(gate, context, findings, notes);
    }

    private static AssemblyMetadata? ReadMetadata(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        using var pe = new PEReader(stream);
        if (!pe.HasMetadata)
            return null;

        // GetMetadataReader can still throw for malformed CLR metadata; let the caller record it
        // as a gate failure rather than silently skipping the assembly.
        var reader = pe.GetMetadataReader();
        var assemblyName = reader.IsAssembly
            ? reader.GetString(reader.GetAssemblyDefinition().Name)
            : Path.GetFileNameWithoutExtension(path);

        var references = new List<string>();
        foreach (var handle in reader.AssemblyReferences)
        {
            var reference = reader.GetAssemblyReference(handle);
            references.Add(reader.GetString(reference.Name));
        }

        var types = new List<string>();
        foreach (var handle in reader.TypeDefinitions)
        {
            var type = reader.GetTypeDefinition(handle);
            var name = reader.GetString(type.Name);
            if (name == "<Module>")
                continue;
            types.Add(Combine(reader.GetString(type.Namespace), name));
        }

        foreach (var handle in reader.TypeReferences)
        {
            var type = reader.GetTypeReference(handle);
            types.Add(Combine(reader.GetString(type.Namespace), reader.GetString(type.Name)));
        }

        return new AssemblyMetadata(path, assemblyName, references, types);
    }

    private static string Combine(string ns, string name) =>
        string.IsNullOrEmpty(ns) ? name : ns + "." + name;

    private static bool IsForbiddenAssemblyName(string name) =>
        ForbiddenAssemblyPrefixes.Any(prefix =>
            name.Equals(prefix, StringComparison.OrdinalIgnoreCase)
            || name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));

    private sealed record AssemblyMetadata(
        string Path,
        string Name,
        IReadOnlyList<string> AssemblyReferences,
        IReadOnlyList<string> TypeNames);
}
