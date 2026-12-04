#!/usr/bin/env bash
# ScriptVersion:2.3

export PATH="[[FunscriptToolboxFolder]]:$PATH"

echo "--- subtitles.create ---"
FunscriptToolbox \
		subtitles.create \
		--updateconfig \
		--config "./--FSTB-SubtitleGenerator.config" \
		--recursive \
		--verbose \
		--autovseq \
		--openbrowser \
		--appupdate \
		"*.mp4" "*.vseq"

read -p "Press [Enter] to continue..."
