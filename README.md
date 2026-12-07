# Docker Startup Doctor

[简体中文](#简体中文)

A Windows Docker CLI plugin that measures Docker Desktop engine startup and lets you start the local Linux engine before you need it.

| Command | Result |
| --- | --- |
| `docker startup report` | Read the local engine logs and show the time to the first listening socket, container loading, and BuildKit initialization. Works with Docker Desktop stopped. |
| `docker startup warmup` | Start Docker Desktop on demand and return when the local Linux engine answers a Docker CLI version query. |

## Install

Use Docker Desktop for Windows in Linux container mode, with `docker desktop start` available. The build uses the Windows .NET Framework 4.x compiler and the standard library. It is tested on Windows x64.

From a PowerShell window opened in the source folder, build and test the plugin. You can also use the compiled Windows ZIP, extract it, and adjust the source path in `Copy-Item`. [Windows download](https://github.com/gemini2778/docker-startup-doctor/releases/latest)

```powershell
.\build.ps1 -Test
$dockerConfig = if ($env:DOCKER_CONFIG) { $env:DOCKER_CONFIG } else { Join-Path $env:USERPROFILE '.docker' }
$pluginDir = Join-Path $dockerConfig 'cli-plugins'
New-Item -ItemType Directory -Path $pluginDir -Force | Out-Null
Copy-Item -LiteralPath '.\dist\docker-startup.exe' -Destination $pluginDir
docker startup --help
```

To uninstall, remove only `docker-startup.exe` from that `cli-plugins` directory.

## Use

```powershell
docker startup report --last 5
docker startup report --log '.\init.log' --last 3 --json
docker startup warmup --timeout 300
```

`report` reads `%LOCALAPPDATA%\Docker\log\vm\init.log` and any numbered rotations beside it. Output starts with the newest run. A dash in the table, or `null` in JSON, means the log is missing an event needed to calculate that duration. The report uses engine log timestamps. `warmup` measures elapsed time from the command to a successful Windows-side query. [Docker engine logs](https://docs.docker.com/engine/daemon/logs/)

The default warmup timeout is 240 seconds. Use warmup before working, or enable **Start Docker Desktop when you sign in** in **Settings → General** to move the cold-start wait to sign-in. [Desktop start command](https://docs.docker.com/reference/cli/docker/desktop/start/) · [Desktop settings](https://docs.docker.com/desktop/settings-and-maintenance/settings/#general)

## 简体中文

这是面向 Windows Docker Desktop Linux 容器模式的 CLI 插件。`docker startup report` 从本机日志读出引擎开放 API、加载容器和初始化 BuildKit 的耗时。引擎关闭时也能读报告。`docker startup warmup` 会按需启动 Desktop，等 Windows 端能读到引擎版本后返回。

在项目目录运行 `.\build.ps1 -Test`，把生成的 `dist\docker-startup.exe` 放进用户的 Docker CLI 插件目录，默认是 `%USERPROFILE%\.docker\cli-plugins`。如果配置了 `DOCKER_CONFIG`，就放在该目录的 `cli-plugins` 子目录。

```powershell
docker startup report --last 5
docker startup warmup --timeout 300
```

可以在开工前先执行 `warmup`，或者启用 Docker Desktop 的登录自启，把等待提前到登录时。优化引擎冷启动本身时，用 `report` 找出占时最长的阶段，改动后再对照同一阶段的耗时。

## License

MIT.
