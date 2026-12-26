# PhotoCleaner

Utility to prepare photos and videos for import into photo managers.

## Documentation

Refer to the [project page][github] for complete usage and configuration.

- **Source Code**: [GitHub][github], holding the source, the issues, and the CI/CD pipelines.
- **Binary Releases**: [GitHub Releases][releases], carrying pre-compiled executables for Windows, Linux, and macOS.
- **Docker Images**: [Docker Hub][dockerhub], carrying container images with all tools pre-installed.

## Docker Tags

The `latest` image is rebuilt weekly to pick up upstream base-image and tool updates.

- `latest`: the newest release, built from the [main branch][main-branch], for `linux/amd64` and `linux/arm64`.
- `X.Y.Z`: a specific release, for the same platforms as `latest`.
- `develop`: the newest pre-release, built from the [develop branch][develop-branch], for `linux/amd64` and `linux/arm64`.
- `X.Y.Z-g<commit>`: a specific pre-release, for the same platforms as `develop`.
- `buildcache-*`: caches for the image build, not images to run.

A pre-release published in 2026 may be `linux/amd64` alone.

## License

Licensed under the [MIT License][license].\
![GitHub License][license-shield]

<!-- Repo -->

[develop-branch]: https://github.com/ptr727/PhotoCleaner/tree/develop
[github]: https://github.com/ptr727/PhotoCleaner
[license]: https://github.com/ptr727/PhotoCleaner/blob/main/LICENSE
[main-branch]: https://github.com/ptr727/PhotoCleaner/tree/main
[releases]: https://github.com/ptr727/PhotoCleaner/releases

<!-- External -->

[dockerhub]: https://hub.docker.com/r/ptr727/photocleaner

<!-- Shields -->

[license-shield]: https://img.shields.io/github/license/ptr727/PhotoCleaner
