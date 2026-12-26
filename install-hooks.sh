#!/bin/sh
# Configure git to use the .githooks folder and mark the hooks executable.
# Runs in any POSIX shell, including git bash on Windows.
set -e

git config core.hooksPath .githooks
chmod +x .githooks/commit-msg .githooks/pre-commit .githooks/pre-push

echo "Git hooks installed."
