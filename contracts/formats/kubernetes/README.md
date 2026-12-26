# Kubernetes client selection

[releases.json](releases.json) records the version choices that Android and desktop make for the same Kubernetes minor release. The protocol number identifies the Android engine interface. The array maps each unique minor to its exact kubectl and Helm versions. Order matches the Android release inventory.

Android checks these three fields against its native release lock. Desktop checks the same fields against its tool catalog. Per-platform binary hashes, download locations and executable formats belong in each client. This file is test data and never authorizes a download.

When adding a release line, update the two catalogs, confirm binary provenance in each project, then revise this file and run both consumers’ tests before advancing their pins.
