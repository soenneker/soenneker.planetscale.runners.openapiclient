using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Configuration;
using Soenneker.Extensions.String;
using Soenneker.Git.Util.Abstract;
using Soenneker.PlanetScale.Runners.OpenApiClient.Utils.Abstract;
using Soenneker.Utils.Dotnet.Abstract;
using Soenneker.Utils.Environment;
using Soenneker.Utils.Process.Abstract;
using System;
using System.Buffers;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Soenneker.Extensions.ValueTask;
using Soenneker.Kiota.Util.Abstract;
using Soenneker.OpenApi.Fixer.Abstract;
using Soenneker.Utils.Directory.Abstract;
using Soenneker.Utils.File.Abstract;
using Soenneker.Utils.File.Download.Abstract;
using Soenneker.Utils.Yaml.Abstract;
using System.Collections.Generic;

namespace Soenneker.PlanetScale.Runners.OpenApiClient.Utils;

public sealed class FileOperationsUtil : IFileOperationsUtil
{
    private static readonly Action<ILogger, string, Exception?> _fileDeleted =
        LoggerMessage.Define<string>(LogLevel.Information, default, "Deleted file: {FilePath}");
    private static readonly Action<ILogger, string, Exception?> _directoryDeleted =
        LoggerMessage.Define<string>(LogLevel.Information, default, "Deleted empty directory: {DirectoryPath}");

    private readonly ILogger<FileOperationsUtil> _logger;
    private readonly IConfiguration _configuration;
    private readonly IGitUtil _gitUtil;
    private readonly IDotnetUtil _dotnetUtil;
    private readonly IKiotaUtil _kiotaUtil;
    private readonly IOpenApiFixer _openApiFixer;
    private readonly IFileDownloadUtil _fileDownloadUtil;
    private readonly IFileUtil _fileUtil;
    private readonly IDirectoryUtil _directoryUtil;
    private readonly IYamlUtil _yamlUtil;

    public FileOperationsUtil(ILogger<FileOperationsUtil> logger, IConfiguration configuration, IGitUtil gitUtil, IDotnetUtil dotnetUtil,
        IFileDownloadUtil fileDownloadUtil, IFileUtil fileUtil, IDirectoryUtil directoryUtil, IKiotaUtil kiotaUtil, IOpenApiFixer openApiFixer,
        IYamlUtil yamlUtil)
    {
        _logger = logger;
        _configuration = configuration;
        _gitUtil = gitUtil;
        _dotnetUtil = dotnetUtil;
        _kiotaUtil = kiotaUtil;
        _openApiFixer = openApiFixer;
        _fileDownloadUtil = fileDownloadUtil;
        _fileUtil = fileUtil;
        _directoryUtil = directoryUtil;
        _yamlUtil = yamlUtil;
    }

    public async ValueTask Process(CancellationToken cancellationToken = default)
    {
        string? localDirectory = _configuration["PlanetScale:LocalDirectory"];
        bool local = !string.IsNullOrWhiteSpace(localDirectory);
        string gitDirectory = local
            ? Path.GetFullPath(localDirectory!)
            : await _gitUtil.CloneToTempDirectory($"https://github.com/soenneker/{Constants.Library.ToLowerInvariantFast()}", cancellationToken: cancellationToken);

        string srcDirectory = Path.Combine(gitDirectory, "src", Constants.Library);
        string projectPath = Path.Combine(srcDirectory, Constants.Library + ".csproj");
        if (!(await _fileUtil.Exists(projectPath)))
            throw new InvalidOperationException($"Expected client project was not found: {projectPath}");

        string targetFilePath = Path.Combine(gitDirectory, "openapi.json");

        await _fileUtil.DeleteIfExists(targetFilePath, cancellationToken: cancellationToken);

        string openApiDocumentUrl = _configuration["PlanetScale:ClientGenerationUrl"] ?? "https://api.planetscale.com/v1/openapi-spec";

        string? filePath = await _fileDownloadUtil.Download(openApiDocumentUrl,
            targetFilePath, fileExtension: ".json", cancellationToken: cancellationToken);

        if (filePath == null)
            throw new InvalidOperationException("PlanetScale OpenAPI document download failed.");

        if (!await StartsWithJsonContainer(filePath, cancellationToken))
        {
            string convertedFilePath = Path.Combine(gitDirectory, "openapi.converted.json");
            await _fileUtil.DeleteIfExists(convertedFilePath, cancellationToken: cancellationToken);
            await _yamlUtil.SaveAsJson(filePath, convertedFilePath, cancellationToken: cancellationToken);
            filePath = convertedFilePath;
        }

        string fixedFilePath = Path.Combine(gitDirectory, "openapi.fixed.json");
        await _fileUtil.DeleteIfExists(fixedFilePath, cancellationToken: cancellationToken);
        await _openApiFixer.Fix(filePath, fixedFilePath, cancellationToken).NoSync();

        await _kiotaUtil.EnsureInstalled(cancellationToken);

        await DeleteAllExceptCsproj(srcDirectory, cancellationToken);

        await _kiotaUtil.Generate(fixedFilePath, "PlanetScaleOpenApiClient", Constants.Library, gitDirectory, cancellationToken).NoSync();
        await _openApiFixer.SanitizeGeneratedEnumMembers(srcDirectory, cancellationToken).NoSync();

        if (!(await _fileUtil.Exists(Path.Combine(srcDirectory, "PlanetScaleOpenApiClient.cs"))))
            throw new InvalidOperationException("Kiota did not generate the PlanetScale client.");

        await BuildAndPush(gitDirectory, projectPath, !local, cancellationToken).NoSync();
    }

    public async ValueTask DeleteAllExceptCsproj(string directoryPath, CancellationToken cancellationToken = default)
    {
        if (!(await _directoryUtil.Exists(directoryPath, cancellationToken)))
        {
            _logger.LogWarning("Directory does not exist: {DirectoryPath}", directoryPath);
            return;
        }

        try
        {
            // Delete all files except .csproj
            List<string> files = await _directoryUtil.GetFilesByExtension(directoryPath, "", true, cancellationToken);
            foreach (string file in files)
            {
                if (!file.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase))
                {
                    try
                    {
                        await _fileUtil.Delete(file, ignoreMissing: true, log: false, cancellationToken);
                        _fileDeleted(_logger, file, null);
                    }
                    catch (Exception ex)
                    {
                        _logger.LogError(ex, "Failed to delete file: {FilePath}", file);
                    }
                }
            }

            // Delete all empty subdirectories
            List<string> dirs = await _directoryUtil.GetAllDirectoriesRecursively(directoryPath, cancellationToken);
            // Process children before parents without allocating LINQ sorting buffers.
            dirs.Sort(static (left, right) => right.Length.CompareTo(left.Length));
            foreach (string dir in dirs)
            {
                try
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (!System.IO.Directory.EnumerateFileSystemEntries(dir).Any())
                    {
                        await _directoryUtil.Delete(dir, cancellationToken);
                        _directoryDeleted(_logger, dir, null);
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Failed to delete directory: {DirectoryPath}", dir);
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "An error occurred while cleaning the directory: {DirectoryPath}", directoryPath);
        }
    }

    private async ValueTask<bool> StartsWithJsonContainer(string path, CancellationToken cancellationToken)
    {
        using var reader = new StreamReader(_fileUtil.OpenRead(path, log: false), bufferSize: 128);
        char[] buffer = ArrayPool<char>.Shared.Rent(128);
        try
        {
            int count;
            while ((count = await reader.ReadAsync(buffer.AsMemory(0, 128), cancellationToken)) != 0)
            {
                ReadOnlySpan<char> text = buffer.AsSpan(0, count).TrimStart();
                if (!text.IsEmpty)
                    return text[0] is '{' or '[';
            }

            return false;
        }
        finally
        {
            ArrayPool<char>.Shared.Return(buffer, clearArray: true);
        }
    }

    private async ValueTask BuildAndPush(string gitDirectory, string projFilePath, bool push, CancellationToken cancellationToken)
    {
        bool successful = await _dotnetUtil.Build(projFilePath, true, "Release", restore: true, cancellationToken: cancellationToken);

        if (!successful)
            throw new InvalidOperationException("Generated PlanetScale client failed to build.");

        if (!push)
            return;

        string gitHubToken = EnvironmentUtil.GetVariableStrict("GH__TOKEN");
        string name = EnvironmentUtil.GetVariableStrict("GIT__NAME");
        string email = EnvironmentUtil.GetVariableStrict("GIT__EMAIL");

        await _gitUtil.CommitAndPush(gitDirectory, $"Update {Constants.Library}", gitHubToken, name, email, cancellationToken);
    }
}
