#!/bin/sh
# Builds BrawlDraftHelper.jar (needs a JDK 17 or newer). Then: java -jar BrawlDraftHelper.jar
set -e
cd "$(dirname "$0")"
rm -rf out && mkdir out
javac -d out BrawlDraftHelper.java
jar cfe BrawlDraftHelper.jar BrawlDraftHelper -C out .
rm -rf out
echo "Built BrawlDraftHelper.jar - run it with:  java -jar BrawlDraftHelper.jar"
