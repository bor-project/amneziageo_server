# Release channels

| Branch | Channel | Tag example | Publication |
| --- | --- | --- | --- |
| `master` | stable | `v1.12.0.0` | GitHub Releases |
| `beta` | beta | `v1.12.0.1-beta.1` | GitHub Releases |
| `test` | test | `v1.12.0.2-test.1` | srvapp |
| `dev` | development | None | None |

Ordinary branch pushes do not publish packages. Stable and beta use the public release workflow after a valid tag push or a manual run. Start a manual run from `master` or `beta` and supply the full tag. Publication creates a missing public Git tag after its builds pass. Stable becomes GitHub `latest`. Beta is a prerelease.

Every build uses the current head of its channel branch. Its artifacts and manifest share the numeric version and source commit. A stable version ends in `.0`. Increase the fourth field for a development or test version. Increase the third field and reset the fourth to zero for a stable release. Do not reuse a numeric version across channels.

## Private test builds

Use a clean checkout of the current `origin/test` on every builder and the same complete `vX.Y.Z.W-test.N` tag on each. Test tags identify releases on srvapp. The test build scripts validate the source commit against the remote branch and the staging script checks that all platform builds came from that commit.

On a native builder, install the .NET, Node, Rust, musl and Docker Buildx tools used by the public release build. A cross-architecture build uses Buildx to run the package builder on the target architecture. Set `AMNEZIAGEO_TEST_BUILDER` to a builder that supports the target, either on its own host or through emulation. If the build account uses a Docker wrapper, its executable path can be set in `AMNEZIAGEO_TEST_DOCKER`. Each build directory contains native packages and Docker archives for the panel and for the standalone Updates, Subscriptions and Configs services.

```sh
deploy/build-test-release.sh x64 v1.12.0.2-test.1 /var/tmp/test-stage/x64
deploy/build-test-release.sh arm64 v1.12.0.2-test.1 /var/tmp/test-stage/arm64
```

Bring both build directories together, stage the release and transfer the result to a private staging directory on srvapp.

```sh
python3 deploy/stage-test-release.py v1.12.0.2-test.1 /var/tmp/test-stage/{x64,arm64,release}
```

For a release limited to x64 hosts, stage the x64 build directory with `--x64-only`.

```sh
python3 deploy/stage-test-release.py --x64-only v1.12.0.2-test.1 /var/tmp/test-stage/{x64,release}
```

Keep the staging directory owned by the publisher account with mode 0700. Run the publisher on srvapp. It verifies the staged assets, signs the manifest and updates the index on the external disk shared with nginx.

The publisher keeps the three most recent releases per product by default. To change the retention limit, set `max_versions` in `/etc/amneziageo-test/publisher.json` on srvapp. A release for selected platforms becomes the current release. Only devices with a compatible package in that release receive the offer.

```sh
amneziageo-publish-test publish server v1.12.0.2-test.1 /var/tmp/test-stage/release
```

The test channel reads the srvapp server feed by default. Stable and Beta retain their existing update sources and registry. [Server test index](https://aleksej.ddns.net/amneziageo/test/server/index.json)
