using BotAgent.Domain.Configuration;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace BotAgent.Adapters.Panel;

/// <summary>Freeze package writes and inspect the candidate as data before replacing the host.</summary>
internal static class PanelDeploymentPlan
{
    internal static string BackupArguments(DeploymentTopology target, bool build, string currentImageId)
    {
        if (!IsImageId(currentImageId)) throw new ArgumentException("invalid_current_image", nameof(currentImageId));
        return "tag " + currentImageId + " " + target.ImageRepository + (build ? ":prev" : ":rollback-current");
    }

    internal static bool IsImageId(string imageId) => imageId.Length == 71
        && imageId.StartsWith("sha256:", StringComparison.Ordinal)
        && imageId.AsSpan(7).IndexOfAnyExcept("0123456789abcdefABCDEF".AsSpan()) < 0;

    internal static string[] DockerArguments(DeploymentTopology t, bool detach, params string[] args) =>
        ["run", "--rm", ..(detach ? new[] { "-d", "--name", t.Project + "-deploy-helper" } : Array.Empty<string>()),
         "-v", "/var/run/docker.sock:/var/run/docker.sock", "-v", t.HostDir + ":" + t.HostDir, "-w", t.HostDir, "-e", "COMPOSE_REMOVE_ORPHANS=0",
         "-e", "BOTAGENT_DEPLOY_APP_DIR=" + t.HostDir, "-e", "BOTAGENT_DEPLOY_MOUNT_DIR=" + t.MountDir,
         "-e", "BOTAGENT_DEPLOY_APP_CONTAINER=" + t.AppContainer, "-e", "BOTAGENT_DEPLOY_NAPCAT_CONTAINER=" + t.NapcatContainer,
         "-e", "BOTAGENT_DEPLOY_COMPOSE_PROJECT=" + t.Project, "-e", "BOTAGENT_DEPLOY_COMPOSE_SERVICE=" + t.Service,
         "-e", "BOTAGENT_DEPLOY_IMAGE_REPOSITORY=" + t.ImageRepository, "docker:cli", ..args];

    // Never log rendered Compose configuration: it may contain credentials. Only its digest crosses into the helper.
    internal static string VerifyCompose(DeploymentTopology target, string json)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        if (root.GetProperty("name").GetString() != target.Project ||
            !root.GetProperty("services").TryGetProperty(target.Service, out var app) ||
            app.GetProperty("container_name").GetString() != target.AppContainer ||
            app.GetProperty("image").GetString() != target.ImageRepository + ":latest")
            throw new InvalidOperationException("deployment_compose_target_mismatch");
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(json)));
    }

    internal static string HelperScript(DeploymentTopology target, bool build, string rollbackImageId, string currentImageId, string pluginRoot, string configHash)
    {
        if (!build && !IsImageId(rollbackImageId)) throw new ArgumentException("invalid_rollback_image", nameof(rollbackImageId));
        var backup = BackupArguments(target, build, currentImageId);
        if (configHash.Length != 64 || configHash.AsSpan().IndexOfAnyExcept("0123456789abcdef".AsSpan()) >= 0)
            throw new ArgumentException("invalid_compose_digest");
        if (!pluginRoot.StartsWith('/') || pluginRoot.Contains('\0'))
            throw new ArgumentException("invalid_plugin_root", nameof(pluginRoot));
        var prepare = build
            ? "docker build -f \"$work/Dockerfile.app\" --iidfile \"$scratch/image\" \"$work\"\ncandidate_image=$(cat \"$scratch/image\")"
            : "candidate_image=" + rollbackImageId;
        return $$$"""
            set -eu
            work={{{Quote(target.HostDir)}}}
            app={{{Quote(target.AppContainer)}}}
            protected={{{Quote(target.NapcatContainer)}}}
            latest={{{Quote(target.ImageRepository + ":latest")}}}
            compose() { docker compose -p {{{Quote(target.Project)}}} --project-directory "$work" -f "$work/docker-compose.yml" "$@"; }
            fingerprint() { docker container inspect --format '{{.Name}} {{.Id}} {{.State.StartedAt}} {{.RestartCount}}' "$protected"; }
            exec > "$work/deploy.last.log" 2>&1
            current_image={{{currentImageId}}}
            plugin_root={{{Quote(pluginRoot)}}}
            scratch=
            candidate_container=
            stopped=0
            tagged=0
            adopting=0
            finish() {
                result=$?
                trap - EXIT HUP INT TERM
                if [ "$stopped" = 1 ] && [ "$adopting" = 0 ]; then
                    if [ "$tagged" = 1 ]; then
                        docker tag "$current_image" "$latest" || result=70
                    fi
                    docker start "$app" || result=70
                fi
                if [ -n "$candidate_container" ]; then docker rm -v "$candidate_container" || true; fi
                if [ -n "$scratch" ]; then
                    rm -f "$scratch/candidate.dll" "$scratch/image"
                    rmdir "$scratch" || true
                fi
                echo EXIT=$result > "$work/deploy.last.exit"
                echo DONE >> "$work/deploy.last.log"
                exit $result
            }
            trap finish EXIT
            trap 'exit 130' INT
            trap 'exit 143' HUP TERM
            before=$(fingerprint)
            case "$before" in "/$protected "*) ;; *) exit 4 ;; esac
            verify_target() {
                digest=$(compose config --format json | sha256sum)
                [ "${digest%% *}" = {{{Quote(configHash)}}} ] || return 4
                owner=$(docker container inspect --format '{{.Name}} {{index .Config.Labels "com.docker.compose.project"}} {{index .Config.Labels "com.docker.compose.service"}}' "$app") || return 4
                [ "$owner" = {{{Quote("/" + target.AppContainer + " " + target.Project + " " + target.Service)}}} ] || return 4
                [ "$(fingerprint)" = "$before" ] || return 4
            }
            verify_target
            scratch=$(mktemp -d "$work/.deploy-preflight.XXXXXX")
            {{{prepare}}}
            candidate_container=$(docker create --network none --entrypoint /bin/true "$candidate_image")
            docker cp "$candidate_container:/app/BotAgent.Headless.dll" "$scratch/candidate.dll"
            chmod 0644 "$scratch/candidate.dll"
            actual_image=$(docker inspect --format '{{.Image}}' "$app")
            if [ "$actual_image" != "$current_image" ]; then exit 4; fi
            verify_target
            networks=$(docker container inspect --format '{{range $n, $_ := .NetworkSettings.Networks}}{{println $n}}{{end}}' "$app")
            # Stop the only writer before inspecting state. No candidate process has run.
            docker stop --time 30 "$app"
            stopped=1
            docker run --rm --network none --read-only --cap-drop ALL --security-opt no-new-privileges \
                --volumes-from "$app:ro" \
                --mount "type=bind,src=$scratch/candidate.dll,dst=/candidate.dll,readonly" \
                --entrypoint dotnet "$current_image" /app/BotAgent.Headless.dll \
                --check-plugin-state "$plugin_root" --candidate /candidate.dll \
                > "$work/deploy.preflight.json"
            docker {{{backup}}}
            tagged=1
            docker tag "$candidate_image" "$latest"
            verify_target
            # Once adoption starts, never automatically reopen data with the old reader.
            adopting=1
            compose up -d --no-deps --no-build --pull never {{{Quote(target.Service)}}}
            now=$(docker container inspect --format '{{range $n, $_ := .NetworkSettings.Networks}}{{println $n}}{{end}}' "$app")
            set -f
            for net in $networks; do
                if ! printf '%s\n' "$now" | grep -Fqx -- "$net"; then docker network connect "$net" "$app"; fi
            done
            [ "$(fingerprint)" = "$before" ]
            """;
    }

    private static string Quote(string text) => "'" + text.Replace("'", "'\\''") + "'";
}
