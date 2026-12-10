using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace BotAgent.ArchitectureProbe;

/// <summary>
/// 一份源码文件的三个视图（三者「按字符位置」一一对应，换行原样保留）：
///   <see cref="Raw" />        原文；
///   <see cref="NoComments" /> 注释被空白替换，字符串/字符字面量原样保留 —— 找 SQL 字面量、File.、DateTimeOffset.Now 用这个；
///   <see cref="CodeOnly" />   注释与字符串/字符字面量内容都被空白替换（插值孔里的代码保留）—— 数花括号、量方法长度用这个。
/// </summary>
internal sealed class SourceFile
{
    public required string RelativePath { get; init; }
    public required string[] Lines { get; init; }
    public required string Raw { get; init; }
    public required string NoComments { get; init; }
    public required string CodeOnly { get; init; }
    public required string[] CodeOnlyLines { get; init; }

    public int LineCount => Lines.Length;
    public bool IsSqlResource => RelativePath.EndsWith(".sql", StringComparison.OrdinalIgnoreCase);
    public string? OwnerProject { get; init; }
    public string? OwnerDirectory { get; init; }

    public string ProjectName => OwnerProject ?? (RelativePath.StartsWith("src/", StringComparison.Ordinal)
        ? RelativePath.Split('/')[1] : "(fixture)");
    public string ProjectRelativePath => OwnerDirectory is not null ? RelativePath[(OwnerDirectory.Length + 1)..]
        : RelativePath.StartsWith("src/", StringComparison.Ordinal) ? string.Join("/", RelativePath.Split('/').Skip(2)) : RelativePath;

    public static SourceFile FromText(string path, string raw, string? project = null, string? directory = null)
    {
        CsharpText.Strip(raw, out var noComments, out var codeOnly);
        if (path.EndsWith(".sql", StringComparison.OrdinalIgnoreCase))
        {
            // SQL resources are command inputs, not C#. Preserve their source for IO
            // accounting and ownership, without inventing C# blocks from SQL syntax.
            noComments = raw;
            codeOnly = new string(raw.Select(c => c is '\r' or '\n' ? c : ' ').ToArray());
        }
        return new SourceFile
        {
            RelativePath = path, Raw = raw, Lines = SourceIndex.SplitLines(raw), OwnerProject = project, OwnerDirectory = directory,
            NoComments = noComments, CodeOnly = codeOnly, CodeOnlyLines = SourceIndex.SplitLines(codeOnly),
        };
    }

    /// <summary>仓库相对路径是否落在指定目录下，如 <c>src/BotAgent.Core/Domain</c>；不做工程模糊匹配。</summary>
    public bool Under(string folder)
    {
        if (string.IsNullOrEmpty(folder) || folder == "." || folder == "/")
        {
            return true; // 空 = 全仓
        }

        var prefix = folder.TrimEnd('/') + "/";
        return RelativePath.StartsWith(prefix, StringComparison.Ordinal);
    }
}

internal sealed record SourceProject(string Name, string RelativePath, IReadOnlyList<string> References, int FileCount,
    IReadOnlyList<string>? BuildReferences = null);

/// <summary>所有实际业务工程的源码与直接项目声明快照；路径相对仓库，不做模糊别名或内容去重。</summary>
internal sealed class SourceIndex
{
    public required string Root { get; init; }
    public required IReadOnlyList<SourceFile> Files { get; init; }
    public IReadOnlyList<SourceProject> Projects { get; init; } = Array.Empty<SourceProject>();

    public int TotalLines => Files.Sum(f => f.LineCount);

    public IEnumerable<SourceFile> In(string folder) => Files.Where(f => f.Under(folder));
    /// <summary>各工程实际的 <c>Domain/</c> 目录（Core 的 Contracts 不算规则，不参与 R6/R7 规模判定）。</summary>
    public IEnumerable<SourceFile> DomainFiles => Files.Where(f =>
        f.ProjectRelativePath.StartsWith("Domain/", StringComparison.Ordinal));
    /// <summary>用例层：Wave3 后 Engine 整体是用例层，Headless 里只剩 <c>Services/**</c>。</summary>
    public IEnumerable<SourceFile> UseCaseFiles => Files.Where(f => f.ProjectName == "BotAgent.Engine"
        || f.ProjectRelativePath.StartsWith("Services/", StringComparison.Ordinal));
    /// <summary>面板：未来独立的 Panel 工程 + 现有 Headless 的 <c>Adapters/Panel/**</c>。</summary>
    public IEnumerable<SourceFile> PanelFiles => Files.Where(f => f.ProjectName == "BotAgent.Panel"
        || f.ProjectRelativePath.StartsWith("Adapters/Panel/", StringComparison.Ordinal));

    public SourceFile? ByPath(string relativePath)
        => Files.FirstOrDefault(f => f.RelativePath.Equals(relativePath, StringComparison.OrdinalIgnoreCase));

    /// <summary>按相对路径排序后的「文件 → 命中数」，只保留命中数 &gt; 0 的项。</summary>
    public IReadOnlyList<(string Path, int Count)> PerFile(string folder, Func<SourceFile, int> measure)
        => In(folder)
            .Select(f => (Path: f.RelativePath, Count: measure(f)))
            .Where(x => x.Count > 0)
            .OrderByDescending(x => x.Count)
            .ThenBy(x => x.Path, StringComparer.Ordinal)
            .ToList();

    public static SourceIndex Load()
    {
        var root = ResolveRepositoryRoot();
        var src = Path.Combine(root, "src");
        if (!Directory.Exists(src)) throw Fault("source_root_missing");
        var roots = new[] { src, Path.Combine(root, "packages"), Path.Combine(root, "contracts"),
            Path.Combine(root, "tools", "BotAgent.PluginBundle") }.Where(Directory.Exists);
        var projectPaths = roots.SelectMany(SourcePaths).Where(p => p.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase))
            .OrderBy(p => p, StringComparer.Ordinal).ToList();
        var names = projectPaths.Select(p => Path.GetFileNameWithoutExtension(p)).ToHashSet(StringComparer.Ordinal);
        var missingProjects = Baseline.RequiredProjects.Where(name => !names.Contains(name)).ToList();
        if (missingProjects.Count > 0)
            throw Fault("required_project_missing:" + string.Join(",", missingProjects));
        if (names.Count != projectPaths.Count) throw Fault("duplicate_project_identity");
        var files = new List<SourceFile>();
        var projects = new List<SourceProject>();
        var linkedSources = new HashSet<string>(StringComparer.Ordinal);
        var schemaInputs = new HashSet<(string Project, string Source)>();
        foreach (var projectPath in projectPaths)
        {
            var name = Path.GetFileNameWithoutExtension(projectPath);
            var relative = Relative(root, projectPath);
            if (!Baseline.AllowedProjectReferences.ContainsKey(name)) throw Fault("unregistered_project:" + name);
            if (relative != $"src/{name}/{name}.csproj"
                && !Baseline.RegisteredPackageContracts.ContainsKey(relative)
                && !Baseline.RegisteredContractProjects.ContainsKey(relative)
                && relative != Baseline.BundleProject) throw Fault("project_layout_unsupported:" + name);
            EnsureBuildBaselineIsDeclared(root);
            var xml = ReadXml(projectPath, relative);
            ValidateSchemaResources(root, relative, xml, schemaInputs);
            if (xml.Descendants().Any(e => e.Name.LocalName == "Import"
                || (e.Name.LocalName == "Compile" && !AllowedCompatibilityLink(root, relative, e) && !AllowedGeneratedTrust(relative, e))
                || (e.Name.LocalName == "EnableDefaultCompileItems" && e.Value.Trim() != "true")))
                throw Fault("project_compile_or_import_unsupported:" + name);
            if (xml.Descendants("Compile").Any(e => AllowedCompatibilityLink(root, relative, e))) linkedSources.Add(Baseline.CompatibilitySourceLinks[relative]);
            // 本探针不求值 MSBuild 条件/属性；不能把无法解释的引用当作不存在。
            var references = new List<string>();
            var buildReferences = new List<string>();
            foreach (var reference in xml.Descendants().Where(e => e.Name.LocalName == "ProjectReference"))
            {
                if (reference.AncestorsAndSelf().Any(e => e.Attributes().Any(a => a.Name.LocalName == "Condition"))
                    && !AllowedSdkReference(relative, reference))
                    throw Fault("conditional_project_reference:" + name);
                var include = reference.Attribute("Include")?.Value;
                if (string.IsNullOrWhiteSpace(include) || include.IndexOfAny(new[] { '$', '*', '?', ';' }) >= 0)
                    throw Fault("project_reference_unsupported:" + name);
                var full = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(projectPath)!, include.Replace('\\', '/')));
                var target = Relative(root, full);
                if (!projectPaths.Contains(full, StringComparer.OrdinalIgnoreCase))
                    throw Fault("project_reference_missing_or_outside_scope:" + name);
                // One explicit compatibility edge only; aliases never remove either source from scanning.
                var storageAlias = name == "BotAgent.Headless"
                    && target == "src/BotAgent.Storage/BotAgent.Storage.csproj"
                    && reference.Attribute("Aliases")?.Value == "StorageModule";
                var buildOnly = name == "BotAgent.Headless"
                    && (target == Baseline.BundleProject || Baseline.RegisteredPackageContracts.ContainsKey(target))
                    && reference.Attribute("ReferenceOutputAssembly")?.Value == "false"
                    && reference.Attribute("Private")?.Value == "false";
                var independentContract = (name == "BotAgent.Core" && Baseline.RegisteredContractProjects.ContainsKey(target))
                    || (Baseline.RegisteredContractProjects.ContainsKey(relative) && relative != Baseline.PluginContractsProject && target == Baseline.PluginContractsProject);
                if (reference.Elements().Any() || reference.Attributes().Any(a => a.Name != "Include"
                    && !(storageAlias && a.Name == "Aliases") && !(buildOnly && (a.Name == "ReferenceOutputAssembly" || a.Name == "Private"))
                    && !(independentContract && a.Name == "GlobalPropertiesToRemove"
                        && a.Value == "Version;AssemblyVersion;FileVersion;InformationalVersion")
                    && !(buildOnly && a.Name == "GlobalPropertiesToRemove"
                        && a.Value == "Version;AssemblyVersion;FileVersion;InformationalVersion;RuntimeIdentifier;SelfContained;OutDir;OutputPath;PublishDir")))
                    throw Fault("project_reference_metadata_unsupported:" + name);
                (buildOnly ? buildReferences : references).Add(target);
            }
            var projectFiles = SourcePaths(Path.GetDirectoryName(projectPath)!).Where(p => p.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)
                || p.EndsWith(".sql", StringComparison.OrdinalIgnoreCase))
                .OrderBy(p => p, StringComparer.Ordinal)
                .Select(p => SourceFile.FromText(Relative(root, p), File.ReadAllText(p), name, Relative(root, Path.GetDirectoryName(projectPath)!))).ToList();
            if (!projectFiles.Any(f => Regex.IsMatch(f.CodeOnly, @"\b(class|struct|interface|record|enum)\s+\w")))
                throw Fault("project_source_empty:" + name);
            files.AddRange(projectFiles);
            projects.Add(new SourceProject(name, relative, references, projectFiles.Count, buildReferences));
        }
        foreach (var link in linkedSources)
            if (!files.Any(f => f.RelativePath == link)) throw Fault("compatibility_source_not_scanned:" + link);
        foreach (var (path, owner) in Baseline.SchemaSqlOwners)
        {
            if (!files.Any(f => f.RelativePath == path)) continue;
            if (!schemaInputs.Contains((owner, path)) || !schemaInputs.Contains(("src/BotAgent.Storage/BotAgent.Storage.csproj", path)))
                throw Fault("historical_schema_input_missing:" + path);
        }
        var index = new SourceIndex { Root = root, Files = files.OrderBy(f => f.RelativePath, StringComparer.Ordinal).ToList(), Projects = projects };
        if (!index.In("src/BotAgent.Core/Domain").Any(f => Regex.IsMatch(f.CodeOnly, @"\b(class|struct|interface|record|enum)\s+\w")))
            throw Fault("core_domain_source_empty");
        if (files.Select(f => f.RelativePath).Distinct(StringComparer.OrdinalIgnoreCase).Count() != files.Count)
            throw Fault("duplicate_source_identity");
        ValidateSolution(index);
        var referenceErrors = ReferenceErrors(projects);
        if (referenceErrors.Count > 0) throw Fault(string.Join(";", referenceErrors));
        return index;
    }

    private static void ValidateSchemaResources(string root, string project, XDocument xml,
        HashSet<(string Project, string Source)> inputs)
    {
        foreach (var resource in xml.Descendants("EmbeddedResource"))
        {
            var include = resource.Attribute("Include")?.Value;
            if (resource.HasElements || resource.Attributes().Any(a => a.Name != "Include" && a.Name != "LogicalName")
                || resource.AncestorsAndSelf().Any(e => e.Attributes().Any(a => a.Name.LocalName == "Condition"))
                || string.IsNullOrWhiteSpace(include) || include.IndexOfAny(['$', '*', '?', ';']) >= 0)
                throw Fault("schema_resource_unsupported:" + project);
            var path = Relative(root, Path.GetFullPath(Path.Combine(root, Path.GetDirectoryName(project)!, include)));
            if (!Baseline.SchemaSqlOwners.TryGetValue(path, out var owner)
                || (project != owner && project != "src/BotAgent.Storage/BotAgent.Storage.csproj")
                || resource.Attribute("LogicalName")?.Value != "BotAgent.Schema." + Path.GetFileName(path)
                || !File.Exists(Path.Combine(root, path)) || !inputs.Add((project, path)))
                throw Fault("schema_resource_owner_or_identity:" + project);
        }
    }

    private static bool AllowedCompatibilityLink(string root, string project, XElement element)
    {
        if (!Baseline.CompatibilitySourceLinks.TryGetValue(project, out var expected) || element.HasElements
            || element.Attributes().Any(a => a.Name != "Include" && a.Name != "Link")
            || element.AncestorsAndSelf().Any(e => e.Attributes().Any(a => a.Name.LocalName == "Condition"))) return false;
        var include = element.Attribute("Include")?.Value;
        if (string.IsNullOrWhiteSpace(include) || include.IndexOfAny(['$', '*', '?', ';']) >= 0) return false;
        var target = Path.GetFullPath(Path.Combine(root, Path.GetDirectoryName(project)!, include));
        return Relative(root, target) == expected && File.Exists(target)
            && element.Attribute("Link")?.Value == "Compatibility/" + Path.GetFileName(expected);
    }

    private static bool AllowedGeneratedTrust(string project, XElement element)
        => project == "src/BotAgent.Headless/BotAgent.Headless.csproj" && !element.HasElements
            && element.Attributes().Count() == 1 && element.Attribute("Include")?.Value == "$(IntermediateOutputPath)plugin-distribution/HostPluginBundle.g.cs"
            && element.Parent?.Name == "ItemGroup" && element.Parent.Parent?.Name == "Target"
            && element.Parent.Parent.Attribute("Name")?.Value == "BuildPluginDistribution";

    private static bool AllowedSdkReference(string project, XElement reference)
    {
        // Each independent project has an explicit, complete public binary dependency set.
        var isContract = Baseline.RegisteredContractProjects.ContainsKey(project) && project != Baseline.PluginContractsProject;
        var isPackage = Baseline.RegisteredPackageContracts.TryGetValue(project, out var contractName);
        if ((!isContract && !isPackage) || reference.Parent?.Name != "ItemGroup"
            || reference.Parent.Attribute("Condition")?.Value != "'$(PluginSdkPath)' == ''"
            || reference.Parent.Parent?.Name != "Project" || reference.Parent.Parent.Attributes().Any(a => a.Name == "Condition")) return false;
        var binary = reference.Document!.Descendants("Reference").ToArray();
        var names = isContract ? new[] { "BotAgent.Plugin.Contracts" }
            : string.IsNullOrEmpty(contractName) ? new[] { "BotAgent.Core", "BotAgent.Plugin.Contracts" }
            : new[] { "BotAgent.Core", "BotAgent.Plugin.Contracts", contractName! };
        return binary.Length == names.Length && names.All(name => binary.Count(item =>
            !item.HasElements && item.Attributes().Count() == 3 && item.Attribute("Include")?.Value == name
            && item.Attribute("HintPath")?.Value == "$(PluginSdkPath)/" + name + ".dll"
            && item.Attribute("Private")?.Value == "false" && item.Parent?.Name == "ItemGroup"
            && item.Parent.Attribute("Condition")?.Value == "'$(PluginSdkPath)' != ''") == 1);
    }

    internal static IReadOnlyList<string> ReferenceErrors(IReadOnlyList<SourceProject> projects)
    {
        var errors = new List<string>();
        var byPath = projects.ToDictionary(p => p.RelativePath, StringComparer.OrdinalIgnoreCase);
        foreach (var project in projects)
        {
            foreach (var path in project.BuildReferences ?? [])
                if (project.Name != "BotAgent.Headless"
                    || (path != Baseline.BundleProject && !Baseline.RegisteredPackageContracts.ContainsKey(path))
                    || !byPath.ContainsKey(path)) errors.Add("forbidden_build_reference:" + project.Name);
            foreach (var path in project.References)
            {
                if (!byPath.TryGetValue(path, out var target)) errors.Add("missing_reference:" + project.Name);
                else if (!Baseline.AllowedProjectReferences.TryGetValue(project.Name, out var allowed)
                    || !allowed.Contains(target.Name, StringComparer.Ordinal))
                    errors.Add("forbidden_reference:" + project.Name + "->" + target.Name);
            }
        }
        var visiting = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        bool Cycle(SourceProject p)
        {
            if (visiting.Contains(p.RelativePath)) return true;
            if (!visited.Add(p.RelativePath)) return false;
            visiting.Add(p.RelativePath);
            foreach (var path in p.References.Concat(p.BuildReferences ?? []))
                if (byPath.TryGetValue(path, out var next) && Cycle(next)) return true;
            visiting.Remove(p.RelativePath);
            return false;
        }
        if (projects.Any(Cycle)) errors.Add("project_reference_cycle");
        return errors;
    }

    /// <summary>
    /// 仓库级构建基线（Directory.Build.props，见 #123）只允许**声明式**的一小组属性：
    /// 不许 Import、不许 Compile、不许任何 Condition —— 否则"某个工程为什么这样编译"就藏进了一个
    /// 谁也不会去读的继承文件里，本探针无法再解释它。子目录里的同名文件一律禁止（只许仓库根一份）。
    /// </summary>
    private static void EnsureBuildBaselineIsDeclared(string root)
    {
        var allowedProps = new HashSet<string>(StringComparer.Ordinal)
        {
            "LangVersion", "Nullable", "ImplicitUsings", "TreatWarningsAsErrors",
            "NuGetAudit", "NuGetAuditMode", "NuGetAuditLevel", "WarningsAsErrors",
            "Deterministic", "ContinuousIntegrationBuild",
            // #122 版本单一真源：这是唯一允许出现在 csproj 之外的版本声明
            "Version",
        };

        var propsPath = Path.Combine(root, "Directory.Build.props");
        if (File.Exists(propsPath))
        {
            var xml = ReadXml(propsPath, "Directory.Build.props");
            foreach (var element in xml.Descendants())
            {
                if (element.Name.LocalName is "Import" or "Compile" or "ProjectReference")
                    throw Fault("build_baseline_unsupported_element:" + element.Name.LocalName);
                if (element.Attributes().Any(a => a.Name.LocalName == "Condition"))
                    throw Fault("build_baseline_condition_unsupported");
                if (element.Parent is not null && element.Parent.Name.LocalName == "PropertyGroup"
                    && !allowedProps.Contains(element.Name.LocalName))
                    throw Fault("build_baseline_unknown_property:" + element.Name.LocalName);
            }

            // 只允许 <Project><PropertyGroup>属性…</PropertyGroup></Project> 这一种形状。
            var project = xml.Root;
            if (project is null || project.Name.LocalName != "Project") throw Fault("build_baseline_unsupported_structure");
            if (project.Attributes().Any()) throw Fault("build_baseline_unsupported_structure");
            foreach (var child in project.Elements())
            {
                if (child.Name.LocalName != "PropertyGroup" || child.Attributes().Any())
                    throw Fault("build_baseline_unsupported_structure");
                foreach (var property in child.Elements())
                    if (!allowedProps.Contains(property.Name.LocalName) || property.HasElements || property.Attributes().Any())
                        throw Fault("build_baseline_unknown_property:" + property.Name.LocalName);
            }
        }

        foreach (var stray in Directory.EnumerateFiles(root, "Directory.Build.*", SearchOption.AllDirectories))
        {
            var relative = Relative(root, stray);
            if (relative.Contains("bin/", StringComparison.OrdinalIgnoreCase)
                || relative.Contains("obj/", StringComparison.OrdinalIgnoreCase)) continue;
            if (relative == "Directory.Build.props") continue;
            throw Fault("inherited_build_settings_unsupported:" + relative);
        }
    }

    private static void ValidateSolution(SourceIndex index)
    {
        var path = Path.Combine(index.Root, "BotAgent.slnx");
        if (!File.Exists(path)) throw Fault("solution_missing");
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var project in ReadXml(path, "BotAgent.slnx").Descendants().Where(e => e.Name.LocalName == "Project"))
        {
            var value = project.Attribute("Path")?.Value;
            if (string.IsNullOrWhiteSpace(value) || value.IndexOfAny(new[] { '$', '*', '?' }) >= 0)
                throw Fault("solution_project_unsupported");
            var full = Path.GetFullPath(Path.Combine(index.Root, value.Replace('\\', '/')));
            var relative = Relative(index.Root, full);
            if (relative.StartsWith("../", StringComparison.Ordinal) || Path.IsPathRooted(relative) || !File.Exists(full))
                throw Fault("solution_project_missing_or_outside_scope");
            if (!paths.Add(relative)) throw Fault("duplicate_solution_project");
        }
        if (index.Projects.Any(p => !paths.Contains(p.RelativePath))) throw Fault("business_project_missing_from_solution");
    }

    private static XDocument ReadXml(string path, string relative)
    {
        try { return XDocument.Load(path); }
        catch (System.Xml.XmlException ex) { throw new InvalidOperationException("source_guard:invalid_xml:" + relative, ex); }
    }

    private static InvalidOperationException Fault(string code) => new("source_guard:" + code);
    private static string Relative(string root, string path) => Path.GetRelativePath(root, path).Replace('\\', '/');

    private static IEnumerable<string> SourcePaths(string directory)
    {
        if ((File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0) throw Fault("reparse_source_unsupported");
        foreach (var path in Directory.EnumerateFileSystemEntries(directory).OrderBy(p => p, StringComparer.Ordinal))
        {
            var name = Path.GetFileName(path);
            if (name.Equals("bin", StringComparison.OrdinalIgnoreCase) || name.Equals("obj", StringComparison.OrdinalIgnoreCase)) continue;
            var attributes = File.GetAttributes(path);
            // 不跟随到代码树之外，也不悄悄漏掉实际可能参与编译的源码链接。
            if ((attributes & FileAttributes.ReparsePoint) != 0) throw Fault("reparse_source_unsupported");
            if ((attributes & FileAttributes.Directory) == 0) yield return path;
            else foreach (var child in SourcePaths(path)) yield return child;
        }
    }

    /// <summary>与 <c>File.ReadAllLines</c> 同口径：末尾换行不多算一行，行尾 \r 去掉。</summary>
    internal static string[] SplitLines(string text)
    {
        var parts = text.Split('\n');
        var count = parts.Length;
        if (count > 0 && parts[count - 1].Length == 0)
        {
            count--;
        }

        var lines = new string[count];
        for (var i = 0; i < count; i++)
        {
            lines[i] = parts[i].EndsWith('\r') ? parts[i][..^1] : parts[i];
        }

        return lines;
    }

    private static string ResolveRepositoryRoot()
    {
        var fromEnv = Environment.GetEnvironmentVariable("BOTAGENT_SRC_ROOT");
        if (!string.IsNullOrWhiteSpace(fromEnv))
        {
            return Path.GetFullPath(fromEnv.Trim()); // 显式无效根也要失败，不退回另一份 checkout。
        }

        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "BotAgent.slnx")))
            {
                return dir.FullName;
            }

            dir = dir.Parent;
        }

        throw Fault("repository_root_missing");
    }
}

/// <summary>
/// 极简 C# 词法扫描：把注释、字符串、字符字面量变成空白，但**保留换行与字符位置**。
/// 为什么需要它：架构探针要量花括号块的长度、要数「代码里」出现的 SQL 字面量，
/// 不能让注释里的一句话或字符串里的一个 <c>{</c> 把统计带偏。
/// 处理范围：行注释、块注释、普通/逐字/原生（<c>"""</c>）字符串、字符字面量、插值孔（孔里算代码，递归处理）。
/// </summary>
internal static class CsharpText
{
    public static void Strip(string text, out string noComments, out string codeOnly)
    {
        var a = new StringBuilder(text.Length);
        var b = new StringBuilder(text.Length);
        var i = 0;
        Scan(text, ref i, text.Length, a, b, holeDepth: 0);

        // 两个视图必须与原文等长：花括号配对与行号定位都依赖「位置一致」。
        if (a.Length < text.Length)
        {
            a.Append(' ', text.Length - a.Length);
        }

        if (b.Length < text.Length)
        {
            b.Append(' ', text.Length - b.Length);
        }

        noComments = a.ToString();
        codeOnly = b.ToString();
    }

    /// <summary>保留字符到两个视图。</summary>
    private static void Keep(StringBuilder a, StringBuilder b, char c)
    {
        a.Append(c);
        b.Append(c);
    }

    /// <summary>抹掉一个字符，但换行原样保留（不然行号会错位）。</summary>
    private static void Blank(StringBuilder a, StringBuilder b, char c)
    {
        a.Append(c == '\n' ? '\n' : ' ');
        b.Append(c == '\n' ? '\n' : ' ');
    }

    /// <summary>
    /// 字符串/字符字面量的**内容**：去注释视图里原样保留（SQL 字面量要能被找到），
    /// 去字符串视图里当空白（里面的花括号不许参与配对）。
    /// </summary>
    private static void StringChar(StringBuilder a, StringBuilder b, char c)
    {
        a.Append(c);
        b.Append(c == '\n' ? '\n' : ' ');
    }

    private static void Scan(string text, ref int i, int end, StringBuilder a, StringBuilder b, int holeDepth)
    {
        // 插值孔里可能出现对象初始化器/代码块的花括号，得自己配平，不能见到第一个 } 就收工。
        var braceDepth = 0;

        while (i < end)
        {
            var c = text[i];

            if (c == '/' && i + 1 < end && text[i + 1] == '/')
            {
                while (i < end && text[i] != '\n')
                {
                    Blank(a, b, text[i]);
                    i++;
                }

                continue;
            }

            if (c == '/' && i + 1 < end && text[i + 1] == '*')
            {
                while (i < end)
                {
                    if (text[i] == '*' && i + 1 < end && text[i + 1] == '/')
                    {
                        Blank(a, b, '*');
                        Blank(a, b, '/');
                        i += 2;
                        break;
                    }

                    Blank(a, b, text[i]);
                    i++;
                }

                continue;
            }

            if (c == '"')
            {
                ScanLiteral(text, ref i, end, a, b, quoteStart: i, dollars: 0);
                continue;
            }

            if ((c == '$' || c == '@') && TryStringStart(text, i, end, out var quoteStart, out var dollars))
            {
                ScanLiteral(text, ref i, end, a, b, quoteStart, dollars);
                continue;
            }

            if (c == '\'')
            {
                ScanCharLiteral(text, ref i, end, a, b);
                continue;
            }

            if (holeDepth > 0 && c == '{')
            {
                braceDepth++;
                Keep(a, b, c);
                i++;
                continue;
            }

            if (holeDepth > 0 && c == '}')
            {
                Keep(a, b, c);
                i++;
                if (braceDepth == 0)
                {
                    return; // 孔到此结束，把控制权交回字符串扫描
                }

                braceDepth--;
                continue;
            }

            Keep(a, b, c);
            i++;
        }
    }

    /// <summary>识别 <c>$"</c> / <c>@"</c> / <c>$@"</c> / <c>$$"""</c> 这类前缀（必须以 $ 或 @ 开头，后面紧跟引号）。</summary>
    private static bool TryStringStart(string text, int i, int end, out int quoteStart, out int dollars)
    {
        quoteStart = i;
        dollars = 0;

        // 前置字符是标识符的一部分时，@ 是「逐字标识符」（@class），不是字符串前缀。
        if (i > 0 && (char.IsLetterOrDigit(text[i - 1]) || text[i - 1] == '_' || text[i - 1] == '.'))
        {
            return false;
        }

        var j = i;
        var ats = 0;
        while (j < end && (text[j] == '$' || text[j] == '@') && dollars + ats < 4)
        {
            if (text[j] == '$')
            {
                dollars++;
            }
            else
            {
                ats++;
            }

            j++;
        }

        if (dollars + ats == 0 || j >= end || text[j] != '"')
        {
            return false;
        }

        quoteStart = j;
        return true;
    }

    private static void ScanLiteral(string text, ref int i, int end, StringBuilder a, StringBuilder b, int quoteStart, int dollars)
    {
        var verbatim = false;
        for (var k = i; k < quoteStart; k++)
        {
            a.Append(text[k]);
            b.Append(' ');
            if (text[k] == '@')
            {
                verbatim = true;
            }
        }

        var run = 0;
        while (quoteStart + run < end && text[quoteStart + run] == '"')
        {
            run++;
        }

        // 逐字字符串（@"…"）的开引号永远只有一个：后面的引号是内容（"" = 一个引号）。
        var opening = verbatim ? 1 : run;
        for (var k = 0; k < opening; k++)
        {
            StringChar(a, b, '"');
        }

        var p = quoteStart + opening;

        // 普通字符串里的 ""（两个引号挨着）就是空串，本身已经开闭成对 —— 不能再往后找闭引号。
        if (!verbatim && run == 2 && dollars == 0)
        {
            i = p;
            return;
        }

        if (!verbatim && run >= 3)
        {
            ScanRawLiteral(text, ref p, end, a, b, run, dollars);
        }
        else
        {
            ScanQuotedLiteral(text, ref p, end, a, b, verbatim, dollars);
        }

        i = p;
    }

    /// <summary>原生字符串 <c>"""…"""</c>：没有转义，靠「不少于起始长度的引号串」收尾，可以跨行。</summary>
    private static void ScanRawLiteral(string text, ref int p, int end, StringBuilder a, StringBuilder b, int run, int dollars)
    {
        while (p < end)
        {
            if (text[p] == '"')
            {
                var r = 0;
                while (p + r < end && text[p + r] == '"')
                {
                    r++;
                }

                for (var k = 0; k < r; k++)
                {
                    StringChar(a, b, '"');
                    p++;
                }

                if (r >= run)
                {
                    return;
                }

                continue;
            }

            if (dollars > 0 && text[p] == '{')
            {
                // In a raw literal the number of dollars sets the delimiter width; smaller brace runs are data.
                var count = 0;
                while (p + count < end && text[p + count] == '{') count++;
                var isHole = count >= dollars;
                for (var k = 0; k < count - (isHole ? 1 : 0); k++) StringChar(a, b, '{');
                p += count;
                if (!isHole) continue;
                Keep(a, b, '{');
                Scan(text, ref p, end, a, b, holeDepth: 1);
                for (var k = 1; k < dollars && p < end && text[p] == '}'; k++, p++) StringChar(a, b, '}');
                continue;
            }

            StringChar(a, b, text[p]);
            p++;
        }
    }

    /// <summary>普通 / 逐字 / 插值字符串（单行或多行的逐字字符串）。</summary>
    private static void ScanQuotedLiteral(string text, ref int p, int end, StringBuilder a, StringBuilder b, bool verbatim, int dollars)
    {
        while (p < end)
        {
            var c = text[p];

            if (verbatim)
            {
                if (c == '"')
                {
                    if (p + 1 < end && text[p + 1] == '"')
                    {
                        StringChar(a, b, '"');
                        StringChar(a, b, '"');
                        p += 2;
                        continue;
                    }

                    StringChar(a, b, '"');
                    p++;
                    return;
                }
            }
            else
            {
                if (c == '\\' && p + 1 < end)
                {
                    StringChar(a, b, c);
                    StringChar(a, b, text[p + 1]);
                    p += 2;
                    continue;
                }

                if (c == '"')
                {
                    StringChar(a, b, '"');
                    p++;
                    return;
                }
            }

            if (dollars > 0 && c == '{')
            {
                if (p + 1 < end && text[p + 1] == '{')
                {
                    StringChar(a, b, '{');
                    StringChar(a, b, '{');
                    p += 2;
                    continue;
                }

                a.Append('{');
                b.Append('{');
                p++;
                var i = p;
                Scan(text, ref i, end, a, b, holeDepth: 1);
                p = i;
                continue;
            }

            if (dollars > 0 && c == '}' && p + 1 < end && text[p + 1] == '}')
            {
                StringChar(a, b, '}');
                StringChar(a, b, '}');
                p += 2;
                continue;
            }

            StringChar(a, b, c);
            p++;
        }
    }

    private static void ScanCharLiteral(string text, ref int i, int end, StringBuilder a, StringBuilder b)
    {
        var p = i;
        StringChar(a, b, '\'');
        p++;

        while (p < end)
        {
            if (text[p] == '\\' && p + 1 < end)
            {
                StringChar(a, b, text[p]);
                StringChar(a, b, text[p + 1]);
                p += 2;
                continue;
            }

            if (text[p] == '\'')
            {
                StringChar(a, b, '\'');
                p++;
                break;
            }

            StringChar(a, b, text[p]);
            p++;
            if (p > i + 10)
            {
                break; // 防呆：十来个字符还没收尾，多半不是字符字面量
            }
        }

        i = p;
    }
}
