using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Primitives;
using WrapperApi.Data;
using WrapperApi.Models;
using WrapperApi.Services;

namespace WrapperApi.Tests;

/// <summary>Defaults, cancelling and deleting for the job types that existed before BioMATCHA.</summary>
[Collection("api")]
public class ExistingJobTests(ApiFixture api)
{
    private static FormCollection Form(params (string, string)[] fields) =>
        new(fields.ToDictionary(f => f.Item1, f => new StringValues(f.Item2)));

    // Only the handling of a finished run is tested, which needs no other services
    private static BackgroundJobService Worker =>
        new(null!, null!, new BackgroundJobQueue(), null!, new ConfigurationBuilder().Build());

    [Fact]
    public void Defaults_are_the_previous_ones()
    {
        Assert.Equal("4.0", JobRequestParser.ParseDxValue(Form()));
        Assert.Null(JobRequestParser.ParseClusterExteriorPores(Form()));
        Assert.False(JobRequestParser.ParseClusterExteriorPores(Form(("clusterExteriorPores", "false"))));
        Assert.True(JobRequestParser.ParseClusterExteriorPores(Form(("clusterExteriorPores", "yes"))));
    }

    [Fact]
    public async Task Migration_clears_the_clustering_value_of_jobs_older_than_the_option()
    {
        await using var db = new DataContext(new DbContextOptionsBuilder<DataContext>()
            .UseNpgsql(api.ConnectionString.Replace("lovamap_tests", "migration_test")).Options);
        var migrator = db.GetService<IMigrator>();
        await migrator.MigrateAsync("20261120062954_AddClusterExteriorPores");
        await db.Database.ExecuteSqlRawAsync("""
            INSERT INTO "Jobs" ("JobId", "FileName", "Status", "SubmittedAt", "JobUploadSucceeded", "Priority",
                "RetryCount", "MaxRetries", "GenerateMesh", "GenerateParticleMesh", "JobType", "ClusterExteriorPores")
            VALUES ('old', 'a', 2, '2026-06-01Z', true, 0, 0, 3, true, false, 1, false),
                   ('new-off', 'b', 2, '2026-12-01Z', true, 0, 0, 3, true, false, 1, false),
                   ('new-on', 'c', 2, '2026-12-01Z', true, 0, 0, 3, true, false, 1, true);
            """);

        await migrator.MigrateAsync();

        var values = await db.Jobs.ToDictionaryAsync(j => j.JobId!, j => j.ClusterExteriorPores);
        Assert.Null(values["old"]);
        Assert.False(values["new-off"]);
        Assert.True(values["new-on"]);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_job_cancelled_while_running_stays_stopped(bool shouldRetry)
    {
        var job = await api.AddJobAsync(j => j.Status = JobStatus.Running);
        await using var workerDb = api.NewDb();
        var tracked = (await workerDb.Jobs.FindAsync(job.Id))!; // the worker's copy, from before the run
        var (http, _) = await api.UserAsync();
        Assert.Equal(HttpStatusCode.OK, (await http.PostAsync($"/jobs/{job.JobId}/cancel", null)).StatusCode);

        await Worker.ApplyResultAsync(workerDb, tracked, new JobRunResult(false, shouldRetry, "killed"), "1", null, null);

        var saved = (await api.FindJobAsync(job.Id))!;
        Assert.Equal(JobStatus.Stopped, saved.Status);
        Assert.Equal("Job cancelled by user", saved.ErrorMessage);
        Assert.Equal(0, saved.RetryCount);
    }

    [Fact]
    public async Task A_job_that_fails_for_good_is_failed()
    {
        var job = await api.AddJobAsync();
        await using var workerDb = api.NewDb();
        var tracked = (await workerDb.Jobs.FindAsync(job.Id))!;

        await Worker.ApplyResultAsync(workerDb, tracked, new JobRunResult(false, false, "bad input"), "1", null, null);

        var saved = (await api.FindJobAsync(job.Id))!;
        Assert.Equal(JobStatus.Failed, saved.Status);
        Assert.Equal("bad input", saved.ErrorMessage);
    }

    [Fact]
    public async Task Cleanup_deletes_current_and_old_output_folders_only_for_that_job()
    {
        var job = await api.AddJobAsync(j => j.Status = JobStatus.Running);
        var name = Path.GetFileNameWithoutExtension(job.FileName);
        var current = Directory.CreateDirectory(Path.Combine(api.OutputDir, name)).FullName;
        var old = Directory.CreateDirectory(Path.Combine(api.OutputDir, $"{name}_20251010_183601")).FullName;
        var unrelated = Directory.CreateDirectory(Path.Combine(api.OutputDir, $"{name}b")).FullName;
        await File.WriteAllTextAsync(Path.Combine(api.InputDir, job.FileName), "{}");
        var (http, _) = await api.UserAsync();

        var response = await http.PostAsync($"/jobs/{job.JobId}/cancel?cleanupFiles=true", null);

        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(2, body.GetProperty("outputDirsDeleted").GetInt32());
        Assert.True(body.GetProperty("inputFileDeleted").GetBoolean());
        Assert.False(Directory.Exists(current) || Directory.Exists(old));
        Assert.True(Directory.Exists(unrelated));
    }

    [Theory]
    [InlineData("cancel")]
    [InlineData("delete")]
    public async Task Removing_a_mesh_job_keeps_its_parents_results(string action)
    {
        var parent = await api.AddJobAsync(j => j.Status = JobStatus.Completed);
        var mesh = await api.AddJobAsync(j =>
        {
            j.JobId = $"{parent.JobId}-mesh-unite";
            j.FileName = parent.FileName;
            j.JobType = JobType.MeshProcessing;
            j.Status = action == "cancel" ? JobStatus.Pending : JobStatus.Failed;
        });
        var results = Directory.CreateDirectory(
            Path.Combine(api.OutputDir, Path.GetFileNameWithoutExtension(parent.FileName))).FullName;
        var (http, _) = await api.UserAsync("Admin");

        var response = action == "cancel"
            ? await http.PostAsync($"/jobs/{mesh.JobId}/cancel?cleanupFiles=true", null)
            : await http.DeleteAsync($"/jobs/{mesh.JobId}");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(Directory.Exists(results));
    }

    [Fact]
    public async Task Deleting_a_job_deletes_its_output_folder()
    {
        var job = await api.AddJobAsync(j => j.Status = JobStatus.Completed);
        var results = Directory.CreateDirectory(
            Path.Combine(api.OutputDir, Path.GetFileNameWithoutExtension(job.FileName))).FullName;
        var (http, _) = await api.UserAsync("Admin");

        Assert.Equal(HttpStatusCode.OK, (await http.DeleteAsync($"/jobs/{job.JobId}")).StatusCode);

        Assert.False(Directory.Exists(results));
    }

    [Theory]
    [InlineData("")]
    [InlineData(".json")]
    public void A_missing_file_name_never_deletes_the_output_root(string fileName)
    {
        var root = Directory.CreateTempSubdirectory().FullName;
        Directory.CreateDirectory(Path.Combine(root, "_other"));
        Assert.Equal(0, FileService.DeleteMatchingOutputDirs(root, fileName));
        Assert.True(Directory.Exists(Path.Combine(root, "_other")));
        Directory.Delete(root, true);
    }
}
