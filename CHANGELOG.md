# Changelog

All notable changes to this package will be documented in this file.

The format is based on [Keep a Changelog](https://keepachangelog.com/en/1.0.0/)
and this project adheres to [Semantic Versioning](https://semver.org/spec/v2.0.0.html).

## [1.0.0] - 2026-12-11

### Added

- Initial UPM package release (`com.jiaozi158.unity-screen-space-path-tracing-urp`) for Unity 6.3+ (URP 17.3+).
- Added a **Compute Shader backend** for Unity 6.7+ (URP 17.7+) with **Unified Ray Tracing (BVH) fallback** (supporting both Hardware RT and Software Compute RT).
- Added automatic reflection probe binding and ambient lighting removal support.
- Added automatic GBuffer and compute shader variants build management.

### Changed

- Improved the quality of adaptive ray marching.
- Increased the maximum samples allowed in Offline Accumulation. (64-bit HDR precision is no longer required)

### Fixed

- Fixed several issues when using multiple cameras with accumulation.
