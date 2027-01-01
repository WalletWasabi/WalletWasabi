#!/usr/bin/env bash
#!nix-shell -i bash -p zip dpkg file curl

#------------------------------------------------------------------------------------#
#  release.sh                                                                        #
#                                                                                    #
#  This script builds the `WalletWasabi.Fluent.Desktop` for all the supported        #
#  platforms, creates the zips and tar.gz files for all of them, creates the .deb    #
#  package and AppImage for Linux.                                                   #
#                                                                                    #
#  The automatic release process have to take these generated assets and upload them #
#  to the CI assets repository so they can be used by other jobs that can generate   #
#  and sign the installers for windows (win ci job) and generate and sign the one    #
#  for macOS (osx job).                                                              #
#------------------------------------------------------------------------------------#
set -xe

# Get the latest Git tag
LATEST_TAG=$(git describe --tags --abbrev=0)
# Extract the version number (strip the first character)
VERSION=${LATEST_TAG:1}
SHORT_VERSION=${VERSION:0:${#VERSION}-2}

# Update ClientVersion in Constants.cs with the version from git tag
CONSTANTS_FILE="./WalletWasabi/Helpers/Constants.cs"
VERSION_ARGS=$(echo "$VERSION" | sed 's/\./, /g')
if [[ "$1" == "dmg" ]]; then
  sed -i '' "s/ClientVersion = new([0-9, ]*);/ClientVersion = new($VERSION_ARGS);/" "$CONSTANTS_FILE"
else
  sed -i "s/ClientVersion = new([0-9, ]*);/ClientVersion = new($VERSION_ARGS);/" "$CONSTANTS_FILE"
fi

# Define project names
DESKTOP="WalletWasabi.Fluent.Desktop"
COORDINATOR="WalletWasabi.Coordinator"
DAEMON="WalletWasabi.Daemon"
DAEMON_PROJECT="./$DAEMON/$DAEMON.csproj"
DESKTOP_PROJECT="./$DESKTOP/$DESKTOP.csproj"
COORDINATOR_PROJECT="./$COORDINATOR/$COORDINATOR.csproj"

# Build directory
ROOT_DIR=$(pwd)
BUILD_DIR="$ROOT_DIR/build"

# Executable name
EXECUTABLE_NAME="wassabee"
COORDINATOR_EXECUTABLE_NAME="wcoordinator"

# Directory where to save the generated packages
PACKAGES_DIR="$ROOT_DIR/packages"

# Common name for all packages
PACKAGE_FILE_NAME_PREFIX="Wasabi-$VERSION"

if [[ "$RUNNER_OS" == "Windows" ]]; then
  ZIP="7z.exe a"
else
  ZIP="zip -r"
fi

if [[ "$RUNNER_OS" == "Windows" ]]; then
  SOURCE_ROOT=$(cygpath -w "$(pwd -P)")  # PathMap expects native path on Windows (e.g. C:\WalletWasabi, not /c/WalletWasabi)
else
  SOURCE_ROOT=$(pwd -P)
fi

if [ "$1" = "wininstaller" ]; then
  # Supported platforms
  PLATFORMS=("win-x64")
  CREATE_WINDOWS_INSTALLER="yes"
  CREATE_DEBIAN_PACKAGE="no"
  RELEASE_NOTE="no"
  SIGN_PGP="no"
  CREATE_OSX_DMG="no"
  PACKAGE_COORDINATOR="no"
elif [ "$1" = "debian" ]; then
  # Supported platforms
  PLATFORMS=("linux-x64" "linux-arm64")
  CREATE_WINDOWS_INSTALLER="no"
  CREATE_DEBIAN_PACKAGE="yes"
  CREATE_APPIMAGE="no"
  RELEASE_NOTE="no"
  SIGN_PGP="no"
  CREATE_OSX_DMG="no"
  PACKAGE_COORDINATOR="yes"
elif [ "$1" = "appimage" ]; then
  # Supported platforms
  PLATFORMS=("linux-x64" "linux-arm64")
  CREATE_WINDOWS_INSTALLER="no"
  CREATE_DEBIAN_PACKAGE="no"
  CREATE_APPIMAGE="yes"
  RELEASE_NOTE="no"
  SIGN_PGP="no"
  CREATE_OSX_DMG="no"
  PACKAGE_COORDINATOR="no"
elif [ "$1" = "dmg" ]; then
  PLATFORMS=("osx-x64" "osx-arm64")
  CREATE_WINDOWS_INSTALLER="no"
  CREATE_DEBIAN_PACKAGE="no"
  RELEASE_NOTE="no"
  SIGN_PGP="no"
  CREATE_OSX_DMG="yes"
  PACKAGE_COORDINATOR="no"
elif [ "$1" = "releasenote" ]; then
  PLATFORMS=()
  CREATE_WINDOWS_INSTALLER="no"
  CREATE_DEBIAN_PACKAGE="no"
  RELEASE_NOTE="yes"
  SIGN_PGP="no"
  CREATE_OSX_DMG="no"
  PACKAGE_COORDINATOR="no"
elif [ "$1" = "gpgsign" ]; then
  PLATFORMS=()
  CREATE_WINDOWS_INSTALLER="no"
  CREATE_DEBIAN_PACKAGE="no"
  RELEASE_NOTE="no"
  SIGN_PGP="yes"
  CREATE_OSX_DMG="no"
  PACKAGE_COORDINATOR="no"
fi

# Remove the build directory if it exists and recreate it
# rm -rf "$BUILD_DIR"
mkdir -p "$BUILD_DIR"

# Create packages directory (where all final packages are saved)
#rm -rf "$PACKAGES_DIR" &&
mkdir -p "$PACKAGES_DIR"

#------------------------------------------------------------------------------------#
# BUILD DESKTOP FOR ALL PLATFORMS                                                    #
#------------------------------------------------------------------------------------#
# Loop through each platform and build the project
for PLATFORM in "${PLATFORMS[@]}"; do
  # Define output directory for the platform
  OUTPUT_DIR=$BUILD_DIR/$PLATFORM

  if [[ "$PACKAGE_COORDINATOR" == "yes" ]]; then
    PROJECTS_TO_BUILD=("$DAEMON_PROJECT" "$DESKTOP_PROJECT" "$COORDINATOR_PROJECT" )
  else
    PROJECTS_TO_BUILD=("$DAEMON_PROJECT" "$DESKTOP_PROJECT" )
  fi

  for PROJECT in "${PROJECTS_TO_BUILD[@]}"; do
    # Build dotnet application
    dotnet restore $PROJECT --locked-mode
    dotnet publish $PROJECT \
            --configuration Release \
            --runtime $PLATFORM \
            --force \
            --output $OUTPUT_DIR \
            --self-contained true \
            --disable-parallel \
            --no-cache \
            --no-restore \
            --property:SelfContained=true \
            --property:VersionPrefix=$VERSION \
            --property:DebugType=none \
            --property:DebugSymbols=false \
            --property:ErrorReport=none \
            --property:DocumentationFile='' \
            --property:Deterministic=true \
            --property:PathMap="$SOURCE_ROOT=/src" \
            /clp:ErrorsOnly
  done

  # Determine executable file extension based on platform
  EXE_FILE_EXTENSION=''
  PLATFORM_PREFIX="${PLATFORM:0:3}"
  if [[ "$PLATFORM_PREFIX" == "win" ]]; then
    EXE_FILE_EXTENSION=".exe"
  fi

  # Rename executables as wassabee and wassabeed
  mv $OUTPUT_DIR/{$DESKTOP,${EXECUTABLE_NAME}}$EXE_FILE_EXTENSION
  mv $OUTPUT_DIR/{$DAEMON,${EXECUTABLE_NAME}d}$EXE_FILE_EXTENSION
  if [[ "$PACKAGE_COORDINATOR" == "yes" ]]; then
    mv $OUTPUT_DIR/{$COORDINATOR,${COORDINATOR_EXECUTABLE_NAME}}$EXE_FILE_EXTENSION
  fi

  # Remove bundled app binaries for other platforms
  BUNDLED_APPS_DIR="$OUTPUT_DIR/BundledApps/Binaries"

  if [[ "${PLATFORM_PREFIX}" == "osx" ]]; then
    if [[ "$PLATFORM" == "osx-arm64" ]]; then
      # Tor is universal and remains in osx64. HWI has a separate arm64 binary.
      find $BUNDLED_APPS_DIR -mindepth 1 -maxdepth 1 -type d ! -name "osx64" ! -name "osx-arm64" -exec rm -rf {} +
      rm "$BUNDLED_APPS_DIR/osx64/hwi"
    else
      find $BUNDLED_APPS_DIR -mindepth 1 -maxdepth 1 -type d ! -name "osx64" -exec rm -rf {} +
    fi
  else
    # For other platforms, the bundled binaries are stored in a folder with the same name as the platform (e.g. linux-x64, linux-arm64 and win-x64).
    find $BUNDLED_APPS_DIR -mindepth 1 -maxdepth 1 -type d ! -name "$PLATFORM" -exec rm -rf {} +
  fi

  # Hack! *.deps.json files contains this SHA516 that depends on the absolute path of
  # the nuget packages. This means that these files are different in different computers
  # and for different users. (End goal: reproducibility)
  if [[ "${PLATFORM_PREFIX}" == "osx" ]]; then
    sed -i '' 's/"sha512": "sha512-[^"]*"/"sha512": ""/g' "$OUTPUT_DIR/$DESKTOP.deps.json"
  else
    sed -i 's/"sha512": "sha512-[^"]*"/"sha512": ""/g' "$OUTPUT_DIR/$DESKTOP.deps.json"
  fi

  # Adjust platform name for macOS
  ALTER_PLATFORM=$PLATFORM
  if [[ "${PLATFORM_PREFIX}" == "osx" ]]; then
    ALTER_PLATFORM="macOS${PLATFORM:3}"
  fi

  # Create compressed package files (.zip and .tar.gz)
  PACKAGE_FILE_NAME=$PACKAGE_FILE_NAME_PREFIX-$ALTER_PLATFORM
  if [[ "${PLATFORM_PREFIX}" == "lin" ]]; then
     if [ -z "$SOURCE_DATE_EPOCH" ]; then
       export SOURCE_DATE_EPOCH=$(git log -1 --pretty=%ct)
     fi

     PARENT_DIR=$(dirname "$OUTPUT_DIR")
     BASE_NAME=$(basename "$OUTPUT_DIR")

     tar --sort=name \
         --mtime="@${SOURCE_DATE_EPOCH}" \
         --owner=0 \
         --group=0 \
         --numeric-owner \
         --transform="s|^$BASE_NAME|WasabiWallet|" \
         --pax-option=exthdr.name=%d/PaxHeaders/%f,delete=atime,delete=ctime \
         -pczf $PACKAGES_DIR/$PACKAGE_FILE_NAME.tar.gz \
         -C "$PARENT_DIR" \
         "$BASE_NAME"
  fi

  pushd "$OUTPUT_DIR" || exit
  $ZIP "$PACKAGES_DIR/$PACKAGE_FILE_NAME.zip" .
  popd || exit

done


#------------------------------------------------------------------------------------#
# CREATE DEBIAN PACKAGE                                                              #
#------------------------------------------------------------------------------------#
if [ "$CREATE_DEBIAN_PACKAGE" = "yes" ]; then
# Create .deb package

for DEBIAN_ZIP_PACKAGE in $PACKAGES_DIR/Wasabi*linux*.zip; do

# Combine paths
CURRENT_ARCH=$(echo "$DEBIAN_ZIP_PACKAGE" | grep -o 'arm64\|x64')
ZIP_PACKAGE=$(basename "$DEBIAN_ZIP_PACKAGE")

DEBIAN_PACKAGE_DIR=$BUILD_DIR/$ZIP_PACKAGE/deb
DEBIAN=$DEBIAN_PACKAGE_DIR/DEBIAN
DEBIAN_USR=$DEBIAN_PACKAGE_DIR/usr
DEBIAN_BIN=$DEBIAN_USR/local/bin

DEBIAN_ARCH_NAME=""
DEBIAN_FULL_PLATFORM_NAME="linux-x64"
DEBIAN_CONTROL_FILE_ARCHITECTURE="amd64"

if [ "$CURRENT_ARCH" = "arm64" ]; then
  DEBIAN_ARCH_NAME="-arm64"
  DEBIAN_FULL_PLATFORM_NAME="linux-arm64"
  DEBIAN_CONTROL_FILE_ARCHITECTURE="arm64"
fi


# Create necessary directories
mkdir -p $DEBIAN
mkdir -p $DEBIAN_BIN
mkdir -p $DEBIAN_USR/share/{applications,icons/hicolor}

# Copy icon files
for ICON_FILE in ./Contrib/Assets/WasabiLogo*.png; do
  SIZE=$(echo "$ICON_FILE" | grep -oP '\d+')
  ICON_DIR="$DEBIAN_USR/share/icons/hicolor/${SIZE}x${SIZE}/apps"
  mkdir -p "$ICON_DIR"
  cp "$ICON_FILE" "$ICON_DIR/$EXECUTABLE_NAME.png"
done

# Calculate package size (in kilobytes)
DEBIAN_PACKAGE_SIZE=$(du -ks --apparent-size "${BUILD_DIR}/${DEBIAN_FULL_PLATFORM_NAME}" | cut -f1)

# Create the control file content
DEBIAN_CONTROL_FILE_CONTENT="Package: ${EXECUTABLE_NAME}
Priority: optional
Section: utils
Maintainer: Wasabi Wallet Team
Version: ${VERSION}
Homepage: https://wasabiwallet.io
Vcs-Git: git://github.com/WalletWasabi/WalletWasabi.git
Vcs-Browser: https://github.com/WalletWasabi/WalletWasabi
Architecture: ${DEBIAN_CONTROL_FILE_ARCHITECTURE}
License: Open Source (MIT)
Installed-Size: ${DEBIAN_PACKAGE_SIZE}
Recommends: policykit-1
Description: open-source, non-custodial, privacy focused Bitcoin wallet
  Built-in Tor, coinjoin, and coin control features."

echo "${DEBIAN_CONTROL_FILE_CONTENT}" > $DEBIAN/control

# Post-installation script content
USR_LOCAL_BIN_DIR="/usr/local/bin"
INSTALL_DIR="${USR_LOCAL_BIN_DIR}/wasabiwallet"
DEBIAN_POST_INST_SCRIPT_CONTENT="#!/usr/bin/env sh
${INSTALL_DIR}/BundledApps/Binaries/${DEBIAN_FULL_PLATFORM_NAME}/hwi installudevrules
exit 0"
echo "${DEBIAN_POST_INST_SCRIPT_CONTENT}" > $DEBIAN/postinst
chmod 0775 ${DEBIAN}/postinst

# Create the desktop file content
DEBIAN_DESKTOP_CONTENT="[Desktop Entry]
Type=Application
Name=Wasabi Wallet
StartupWMClass=Wasabi Wallet
GenericName=Bitcoin Wallet
Comment=Privacy focused Bitcoin wallet.
Icon=${EXECUTABLE_NAME}
Terminal=false
Exec=${EXECUTABLE_NAME}
Categories=Office;Finance;
Keywords=bitcoin;wallet;crypto;blockchain;wasabi;privacy;anon;awesome;"

# Write the content to the file
DEBIAN_DESKTOP="${DEBIAN_USR}/share/applications/${EXECUTABLE_NAME}.desktop"
echo "${DEBIAN_DESKTOP_CONTENT}" > $DEBIAN_DESKTOP
chmod 0644 $DEBIAN_DESKTOP

# Copy the build to into the debian package structure
cp -a "${BUILD_DIR}/${DEBIAN_FULL_PLATFORM_NAME}" $DEBIAN_BIN/wasabiwallet

# Create wrapper scripts
echo "#!/usr/bin/env sh
\"${INSTALL_DIR}/${EXECUTABLE_NAME}\" \"\$@\"" > ${DEBIAN_BIN}/${EXECUTABLE_NAME}

echo "#!/usr/bin/env sh
\"${INSTALL_DIR}/${EXECUTABLE_NAME}d\" \"\$@\"" > ${DEBIAN_BIN}/${EXECUTABLE_NAME}d

# Remove execution to everything except for executables and their wrapper scripts
chmod 0755 ${DEBIAN_BIN}/wasabiwallet
find ${DEBIAN_BIN}/wasabiwallet -type f -exec chmod 644 {} \;
find ${DEBIAN_BIN}/wasabiwallet -type d -not -path ${DEBIAN_BIN}/wasabiwallet -exec chmod 755 {} \;
chmod 0755 ${DEBIAN_BIN}/wasabiwallet/${EXECUTABLE_NAME}{,d}
chmod 0755 ${DEBIAN_BIN}/${EXECUTABLE_NAME}{,d}

# Make bundled binaries executable (hwi and tor)
DEBIAN_BUNDLED_BINARIES="${DEBIAN_BIN}/wasabiwallet/BundledApps/Binaries/${DEBIAN_FULL_PLATFORM_NAME}"
chmod 0755 "${DEBIAN_BUNDLED_BINARIES}/hwi"
chmod 0755 "${DEBIAN_BUNDLED_BINARIES}/Tor/tor"

if [[ "$PACKAGE_COORDINATOR" == "yes" ]]; then
  # Create wrapper scripts
  echo "#!/usr/bin/env sh
  \"${INSTALL_DIR}/${COORDINATOR_EXECUTABLE_NAME}\" \"\$@\"" > ${DEBIAN_BIN}/${COORDINATOR_EXECUTABLE_NAME}

  # Remove execution to everything except for executables and their wrapper scripts
  chmod 0755 ${DEBIAN_BIN}/wasabiwallet/${COORDINATOR_EXECUTABLE_NAME}
  chmod 0755 ${DEBIAN_BIN}/${COORDINATOR_EXECUTABLE_NAME}

fi

# Build the .deb package
dpkg-deb -Zxz --root-owner-group --build "${DEBIAN_PACKAGE_DIR}" "$PACKAGES_DIR/${PACKAGE_FILE_NAME_PREFIX}${DEBIAN_ARCH_NAME}.deb"

done
fi

#------------------------------------------------------------------------------------#
# CREATE APPIMAGE                                                                    #
#------------------------------------------------------------------------------------#
if [ "$CREATE_APPIMAGE" = "yes" ]; then

# appimagetool for x86_64 (used to build both x64 and arm64 AppImages) and the AppImage runtime for each
# architecture. Both are pinned to a release and hash checked on every run; the "continuous" tags they would
# otherwise come from are mutable.
# Hashes: gh api repos/<owner>/<repo>/releases/tags/<tag> --jq '.assets[] | "\(.name) \(.digest)"'
APPIMAGETOOL_VERSION="1.9.1"
APPIMAGETOOL_SHA256="ed4ce84f0d9caff66f50bcca6ff6f35aae54ce8135408b3fa33abfc3cb384eb0"
APPIMAGE_RUNTIME_VERSION="20251108"
APPIMAGE_RUNTIME_X86_64_SHA256="2fca8b443c92510f1483a883f60061ad09b46b978b2631c807cd873a47ec260d"
APPIMAGE_RUNTIME_AARCH64_SHA256="00cbdfcf917cc6c0ff6d3347d59e0ca1f7f45a6df1a428a0d6d8a78664d87444"
APPIMAGETOOL_DIR="$BUILD_DIR/appimagetool"

# download_verified <destination> <url> <sha256>
download_verified() {
  curl -fL --retry 3 --retry-delay 2 --retry-all-errors -o "$1" "$2"
  echo "$3  $1" | sha256sum -c -
}

rm -rf "$BUILD_DIR"/appimagetool*
mkdir -p "$APPIMAGETOOL_DIR"
download_verified "$APPIMAGETOOL_DIR/appimagetool-x86_64.AppImage" \
  "https://github.com/AppImage/appimagetool/releases/download/$APPIMAGETOOL_VERSION/appimagetool-x86_64.AppImage" \
  "$APPIMAGETOOL_SHA256"
download_verified "$APPIMAGETOOL_DIR/runtime-x86_64" \
  "https://github.com/AppImage/type2-runtime/releases/download/$APPIMAGE_RUNTIME_VERSION/runtime-x86_64" \
  "$APPIMAGE_RUNTIME_X86_64_SHA256"
download_verified "$APPIMAGETOOL_DIR/runtime-aarch64" \
  "https://github.com/AppImage/type2-runtime/releases/download/$APPIMAGE_RUNTIME_VERSION/runtime-aarch64" \
  "$APPIMAGE_RUNTIME_AARCH64_SHA256"
chmod +x "$APPIMAGETOOL_DIR/appimagetool-x86_64.AppImage"

# Extract appimagetool (needed for environments without FUSE like Docker/CI)
pushd "$APPIMAGETOOL_DIR" || exit
./appimagetool-x86_64.AppImage --appimage-extract > /dev/null
mv squashfs-root/AppRun appimagetool
mv squashfs-root/usr .
rm -rf squashfs-root appimagetool-x86_64.AppImage
popd || exit

APPIMAGETOOL="$APPIMAGETOOL_DIR/appimagetool"

for LINUX_ZIP_PACKAGE in $PACKAGES_DIR/Wasabi*linux*.zip; do

# Determine architecture from package name
CURRENT_ARCH=$(echo "$LINUX_ZIP_PACKAGE" | grep -o 'arm64\|x64')
ZIP_PACKAGE=$(basename "$LINUX_ZIP_PACKAGE")

APPIMAGE_ARCH_NAME=""
APPIMAGE_FULL_PLATFORM_NAME="linux-x64"
# appimagetool uses x86_64 for x64 architecture
APPIMAGE_ARCH="x86_64"

if [ "$CURRENT_ARCH" = "arm64" ]; then
  APPIMAGE_ARCH_NAME="-arm64"
  APPIMAGE_FULL_PLATFORM_NAME="linux-arm64"
  APPIMAGE_ARCH="aarch64"
fi

APPIMAGE_BUILD_DIR="$BUILD_DIR/$ZIP_PACKAGE/appimage"
APPDIR="$APPIMAGE_BUILD_DIR/AppDir"
APPDIR_USR="$APPDIR/usr"
APPDIR_BIN="$APPDIR_USR/bin"

# Create AppDir structure
mkdir -p "$APPDIR_BIN"
mkdir -p "$APPDIR_USR/share/applications"
mkdir -p "$APPDIR_USR/share/icons/hicolor"

# Copy application files
cp -a "${BUILD_DIR}/${APPIMAGE_FULL_PLATFORM_NAME}/." "$APPDIR_BIN/"

# Copy icon files to AppDir
for ICON_FILE in ./Contrib/Assets/WasabiLogo*.png; do
  SIZE=$(echo "$ICON_FILE" | grep -oP '\d+')
  ICON_DIR="$APPDIR_USR/share/icons/hicolor/${SIZE}x${SIZE}/apps"
  mkdir -p "$ICON_DIR"
  cp "$ICON_FILE" "$ICON_DIR/$EXECUTABLE_NAME.png"
done

# Copy the 256x256 icon to the root of AppDir (required by AppImage spec)
cp "./Contrib/Assets/WasabiLogo256.png" "$APPDIR/$EXECUTABLE_NAME.png"

# Create the desktop file
APPIMAGE_DESKTOP_CONTENT="[Desktop Entry]
Type=Application
Name=Wasabi Wallet
StartupWMClass=Wasabi Wallet
GenericName=Bitcoin Wallet
Comment=Privacy focused Bitcoin wallet.
Icon=${EXECUTABLE_NAME}
Terminal=false
Exec=${EXECUTABLE_NAME}
Categories=Office;Finance;
Keywords=bitcoin;wallet;crypto;blockchain;wasabi;privacy;anon;awesome;"

echo "${APPIMAGE_DESKTOP_CONTENT}" > "$APPDIR/$EXECUTABLE_NAME.desktop"
chmod 0644 "$APPDIR/$EXECUTABLE_NAME.desktop"

# Also create in standard location
cp "$APPDIR/$EXECUTABLE_NAME.desktop" "$APPDIR_USR/share/applications/"

# Create the AppRun script
echo '#!/bin/sh
HERE="$(dirname "$(readlink -f "${0}")")"
export PATH="${HERE}/usr/bin:${PATH}"
exec "${HERE}/usr/bin/'"${EXECUTABLE_NAME}"'" "$@"' > "$APPDIR/AppRun"
chmod 0755 "$APPDIR/AppRun"

# Make executables executable
chmod 0755 "$APPDIR_BIN/${EXECUTABLE_NAME}"
chmod 0755 "$APPDIR_BIN/${EXECUTABLE_NAME}d"

# Set proper permissions for the rest
find "$APPDIR_BIN" -type f -name "*.so" -exec chmod 0755 {} \;
find "$APPDIR_BIN" -type f -name "*.so.*" -exec chmod 0755 {} \;

# Make bundled binaries executable
if [ -d "$APPDIR_BIN/BundledApps/Binaries/${APPIMAGE_FULL_PLATFORM_NAME}" ]; then
  find "$APPDIR_BIN/BundledApps/Binaries/${APPIMAGE_FULL_PLATFORM_NAME}" -type f -executable -exec chmod 0755 {} \;
  # hwi and tor binaries
  for BINARY in hwi tor; do
    if [ -f "$APPDIR_BIN/BundledApps/Binaries/${APPIMAGE_FULL_PLATFORM_NAME}/$BINARY" ]; then
      chmod 0755 "$APPDIR_BIN/BundledApps/Binaries/${APPIMAGE_FULL_PLATFORM_NAME}/$BINARY"
    fi
  done
fi

# Build the AppImage
APPIMAGE_FILE_NAME="${PACKAGE_FILE_NAME_PREFIX}${APPIMAGE_ARCH_NAME}.AppImage"
ARCH="$APPIMAGE_ARCH" "$APPIMAGETOOL" --runtime-file "$APPIMAGETOOL_DIR/runtime-$APPIMAGE_ARCH" "$APPDIR" "$PACKAGES_DIR/$APPIMAGE_FILE_NAME"

done
fi

#------------------------------------------------------------------------------------#
# CREATE WINDOWS INSTALLER                                                           #
#------------------------------------------------------------------------------------#
if [ "$CREATE_WINDOWS_INSTALLER" = "yes" ]; then
WIX_BIN_DIR="$WIX/bin"
WINDOWS_INSTALLER_DIR="WalletWasabi.WindowsInstaller"
CANDLE_EXE="$WIX_BIN_DIR/"candle
LIGHT_EXE="$WIX_BIN_DIR"/light
HEAT_EXE="$WIX_BIN_DIR"/heat
BUILD_INSTALLER_DIR="$BUILD_DIR/win-installer"
WINDOWS_PACKAGE_BUILD_DIR="$BUILD_DIR"/win-x64

mkdir -p "$BUILD_INSTALLER_DIR"
"$HEAT_EXE" dir $WINDOWS_PACKAGE_BUILD_DIR \
    -o $WINDOWS_INSTALLER_DIR/ComponentsGenerated.wxs \
    -cg PublishedComponents \
    -pog Binaries \
    -dr INSTALLFOLDER \
    -srd -scom -ag -sfrag -sreg

# Compile the .wxs file to .wixobj
"$CANDLE_EXE" \
    $WINDOWS_INSTALLER_DIR/*.wxs \
    -arch x64 \
    -dBuildVersion=$VERSION \
    -dDesktopProjectDir=$DESKTOP \

# Link the .wixobj file to create the .msi installer
"$LIGHT_EXE" \
    *.wixobj \
    -loc $WINDOWS_INSTALLER_DIR/Common.wxl \
    -ext "$WIX_BIN_DIR/WixUIExtension.dll" \
    -ext "$WIX_BIN_DIR/WixUtilExtension.dll" \
    -b $WINDOWS_PACKAGE_BUILD_DIR \
    -out $PACKAGES_DIR/$PACKAGE_FILE_NAME_PREFIX.msi

# Remove unwanted file
rm $PACKAGES_DIR/*.wixpdb

# Define paths (using your existing variables)
SIGNTOOL="azuresigntool"

"$SIGNTOOL" sign \
    -kvu "https://wasabiwallet.vault.azure.net/" \
    -kvc "WasabiCodeSignCert" \
    -kvi "$AZURE_CLIENT_ID" \
    -kvs "$AZURE_CLIENT_SECRET" \
    --azure-key-vault-tenant-id "$AZURE_TENANT_ID" \
    -tr "http://timestamp.digicert.com" \
    "$PACKAGES_DIR/$PACKAGE_FILE_NAME_PREFIX.msi"
fi

#------------------------------------------------------------------------------------#
# CREATE OSX .DMG                                                                    #
#------------------------------------------------------------------------------------#
if [ "$CREATE_OSX_DMG" = "yes" ]; then

for OSX_ZIP_PACKAGE in $PACKAGES_DIR/Wasabi*macOS*.zip; do
# Combine paths
CURRENT_ARCH=$(echo "$OSX_ZIP_PACKAGE" | grep -o 'arm64\|x64')
ZIP_PACKAGE=$(basename "$OSX_ZIP_PACKAGE")
OSX_BUILD_DIR="$BUILD_DIR/$ZIP_PACKAGE/osx"
DMG_PATH="$OSX_BUILD_DIR/dmg"
APP_NAME="Wasabi Wallet.app"
APP_PATH="$DMG_PATH/$APP_NAME"
APP_CONTENTS_PATH="$APP_PATH/Contents"
APP_MACOS_PATH="$APP_CONTENTS_PATH/MacOS"
APP_RES_PATH="$APP_CONTENTS_PATH/Resources"
INFO_FILE_PATH="$APP_CONTENTS_PATH/Info.plist"
APP_NOTARIZE_FILE_PATH="$OSX_ZIP_PACKAGE"

mkdir -p "$APP_RES_PATH"

unzip "$PACKAGES_DIR/$PACKAGE_FILE_NAME_PREFIX-macOS-$CURRENT_ARCH.zip" -d "$APP_MACOS_PATH"

# Convert x64 to x86_64 for LSArchitecturePriority
if [ "$CURRENT_ARCH" = "x64" ]; then
    PLIST_ARCHITECTURE="x86_64"
else
    PLIST_ARCHITECTURE="$CURRENT_ARCH"
fi

echo "<?xml version=\"1.0\" encoding=\"UTF-8\"?>
<!DOCTYPE plist PUBLIC \"-//Apple//DTD PLIST 1.0//EN\" \"http://www.apple.com/DTDs/PropertyList-1.0.dtd\">
<plist version=\"1.0\">
<dict>
	<key>LSArchitecturePriority</key>
	<array>
		<string>$PLIST_ARCHITECTURE</string>
	</array>
	<key>CFBundleIconFile</key>
	<string>WasabiLogo.icns</string>
	<key>CFBundlePackageType</key>
	<string>APPL</string>
	<key>CFBundleShortVersionString</key>
	<string>$SHORT_VERSION</string>
	<key>CFBundleVersion</key>
	<string>$SHORT_VERSION</string>
	<key>CFBundleExecutable</key>
	<string>wassabee</string>
	<key>CFBundleName</key>
	<string>Wasabi Wallet</string>
	<key>CFBundleIdentifier</key>
	<string>zksnacks.wasabiwallet</string>
	<key>NSHighResolutionCapable</key>
	<true/>
	<key>NSAppleScriptEnabled</key>
	<true/>
	<key>LSApplicationCategoryType</key>
	<string>public.app-category.finance</string>
	<key>CFBundleInfoDictionaryVersion</key>
	<string>6.0</string>
</dict>
</plist>" > "$INFO_FILE_PATH"

mkdir -p $DMG_PATH/.fseventsd/
echo 'H4sIAAAAAAAAEzIK9nHZ4u1R/ZkBCN6vbgRRDC4MDIxMDFDQt6oRxoSL6bkExweX5BelMhhAtYQy
NDBsY4TKhuXnlOameibn5+llJucVM2yHGhHK3MCwFaYoKTE5O70ovzQvhaEKKt8AtHcDpry+T356
fnx5ZklGfElqRUl8cW5iTo5eQV46Qw9UoyBjA8NGqEbHgoKczOTEksx8oM0ToAoYGRwYNkEVAAAA
AP//AwDwiBgo8wAAAA==' | base64 -d > "$DMG_PATH/.fseventsd/000000000081abf0"
echo 'H4sIAAAAAAAAEzIM9nGpVFt51IqBgUEvrTi1LDWvpDhFvzhHNzk/tyCxhOH76kYGKGBk+IHgKAIA
AAD//wMAmAcQvToAAAA=' | base64 -d > "$DMG_PATH/.fseventsd/000000000081abf1"
echo '5D4F6D41-8967-4D1E-9953-35A263D5EFDF' > "$DMG_PATH/.fseventsd/fseventsd-uuid"

# Give read/write to owner, read to group and others and, remove write to group and others
chmod -R u+rwX,go+rX,go-w "$APP_PATH"

ENTITLEMENTS_PATH="$OSX_BUILD_DIR/entitlements.plist"
echo '
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0">
<dict>
	<key>com.apple.security.cs.allow-jit</key>
	<true/>
	<key>com.apple.security.cs.allow-unsigned-executable-memory</key>
	<true/>
	<key>com.apple.security.cs.allow-dyld-environment-variables</key>
	<true/>
	<key>com.apple.security.cs.disable-library-validation</key>
	<true/>
</dict>
</plist>' > "$ENTITLEMENTS_PATH"

#Add logo
cp ./Contrib/Assets/WasabiLogo.icns "$APP_RES_PATH/WasabiLogo.icns"
cp -r ./Contrib/Assets/.background "$DMG_PATH/.background"
cp ./Contrib/Assets/.DS_Store.dat "$DMG_PATH/.DS_Store"

# Separate files in wasabi executables, non-wasabi executables (tor, bitcoin and so on) and the rest
NON_EXECUTABLES=()
OTHER_EXECUTABLES=()
WASSABEE_EXECUTABLE=()
WASSABEED_EXECUTABLE=()
while IFS= read -r -d '' file; do
  # Check if the file is a Mach-O executable
  if file "$file" | grep -q 'Mach-O.* executable'; then
    case "$(basename "$file")" in
      "wassabee")
        WASSABEE_EXECUTABLE+=("$file")
        ;;
      "wassabeed")
        WASSABEED_EXECUTABLE+=("$file")
        ;;
      *)
        OTHER_EXECUTABLES+=("$file")
        ;;
    esac
  else
    NON_EXECUTABLES+=("$file")
  fi
done < <(find "$APP_PATH" -type f -print0)

EXECUTABLES=("${OTHER_EXECUTABLES[@]}" "${WASSABEED_EXECUTABLE[@]}" "${WASSABEE_EXECUTABLE[@]}")
chmod u+x "${EXECUTABLES[@]}"

CERT_PATH="MacCertificate.cer"
P12_PATH="MacP12.p12"
PROFILE_NAME="WasabiNotarize"

KEYCHAIN_NAME="build.keychain-db"
KEYCHAIN_PATH="$HOME/Library/Keychains/$KEYCHAIN_NAME"
KEYCHAIN_PASSWORD="hello123"

# Create temporary keychain
security create-keychain -p ${KEYCHAIN_PASSWORD} ${KEYCHAIN_NAME}
security set-keychain-settings ${KEYCHAIN_NAME}
security unlock-keychain -p ${KEYCHAIN_PASSWORD} ${KEYCHAIN_NAME}
security list-keychains -s ${KEYCHAIN_NAME}

# Import the certificate and private key into the temporary keychain
security import ${CERT_PATH} -k ${KEYCHAIN_PATH} -T /usr/bin/codesign
security import ${P12_PATH} -k ${KEYCHAIN_PATH} -P ${MAC_P12_PASSWORD} -T /usr/bin/codesign

# Grant access to the certificate and private key without a prompt
security set-key-partition-list -S apple-tool:,apple: -k "$KEYCHAIN_PASSWORD" $KEYCHAIN_PATH

# Create notary profile
xcrun notarytool store-credentials ${PROFILE_NAME} --apple-id ${MAC_APPLEID} --team-id ${MAC_TEAMID} --password ${MAC_APPLEPSSWD}

# Signing all files in order (wassabee at the end)
SIGN_ARGUMENTS="--sign ${MAC_TEAMID} --verbose --force --options runtime --timestamp --entitlements $ENTITLEMENTS_PATH"
ALL_FILES=("${NON_EXECUTABLES[@]}" "${EXECUTABLES[@]}")
for file in "${ALL_FILES[@]}"; do
  codesign $SIGN_ARGUMENTS "$file"
done

if ! codesign -dv --verbose=4 "$APP_PATH" 2>&1 | grep -q 'Authority=Developer ID Application: zkSNACKs Ltd.'; then
    echo "App signing verification failed"
    security delete-keychain ${KEYCHAIN_NAME}
    exit 1
fi

# Notarization
ditto -c -k --keepParent "$APP_PATH" "$APP_NOTARIZE_FILE_PATH"

xcrun notarytool submit --wait --apple-id "${MAC_APPLEID}" -p "WasabiNotarize" "$APP_NOTARIZE_FILE_PATH"

# Stapling
spctl -a -t exec -vv "$APP_PATH"

# Verification
if [ $? -ne 0 ]; then
  echo "App stapling verification failed"
  security delete-keychain ${KEYCHAIN_NAME}
  exit 1
fi

DMG_ARCH_NAME=""
if [ "$CURRENT_ARCH" = "arm64" ]; then
  DMG_ARCH_NAME="-arm64"
fi

DMG_UNZIPPED_FILE_PATH="$OSX_BUILD_DIR/Wasabi.tmp.dmg"
DMG_FILE_PATH="$DMG_PATH/$PACKAGE_FILE_NAME_PREFIX$DMG_ARCH_NAME.dmg"

# Create the dmg
ln -s /Applications "$DMG_PATH"
hdiutil create "$DMG_UNZIPPED_FILE_PATH" -ov -volname "Wasabi Wallet" -fs HFS+ -srcfolder "$DMG_PATH"
hdiutil convert "$DMG_UNZIPPED_FILE_PATH" -format UDZO -o "$DMG_FILE_PATH"

codesign $SIGN_ARGUMENTS "$DMG_FILE_PATH"

if ! codesign -dv --verbose=4 "$DMG_FILE_PATH" 2>&1 | grep -q 'Authority=Developer ID Application: zkSNACKs Ltd.'; then
    echo "DMG signing verification failed"
    security delete-keychain ${KEYCHAIN_NAME}
    exit 1
fi

# Notarization and verification
if ! xcrun notarytool submit --wait --apple-id "${MAC_APPLEID}" -p "WasabiNotarize" "$DMG_FILE_PATH" | grep -q "Accepted"; then
    echo "DMG notarization failed"
    security delete-keychain ${KEYCHAIN_NAME}
    exit 1
fi

# Stapling
xcrun stapler staple "$DMG_FILE_PATH"

# Verify stapling
xcrun stapler validate "$DMG_FILE_PATH"

if [ $? -ne 0 ]; then
    echo "DMG stapling verification failed"
    security delete-keychain ${KEYCHAIN_NAME}
    exit 1
fi

security delete-keychain ${KEYCHAIN_NAME}

mv "$DMG_FILE_PATH" "$PACKAGES_DIR"

done
fi

#------------------------------------------------------------------------------------#
# SIGN EVERYTHING                                                                    #
#------------------------------------------------------------------------------------#
if [ "$SIGN_PGP" = "yes" ]; then
P384_PUBKEY=$(awk -F'"' '/const string WasabiP384PubKey =/ {print $2}' "$CONSTANTS_FILE")
test -n "$P384_PUBKEY"
pushd "$PACKAGES_DIR" || exit
for FILE in ./*; do
  sha256sum "$FILE" >> SHA256SUMS
  gpg --armor --detach-sign --output "$FILE.asc" "$FILE"
done
gpg --sign --digest-algo sha256 -a --clearsign --armor --output SHA256SUMS.asc SHA256SUMS

echo "
#r \"nuget:NBitcoin\"
open System
open System.IO
open System.Security.Cryptography
open NBitcoin

let args = Environment.GetCommandLineArgs()
let wasabiPrivateKey = Key.Parse(Environment.GetEnvironmentVariable(\"SIGNING_WASABI_KEY\"), Network.Main)
let p384Key = ECDsa.Create()
p384Key.ImportFromPem(Environment.GetEnvironmentVariable(\"SIGNING_P384_KEY\").AsSpan())
if p384Key.ExportParameters(false).Curve.Oid.Value <> ECCurve.NamedCurves.nistP384.Oid.Value || Convert.ToBase64String(p384Key.ExportSubjectPublicKeyInfo()) <> args[3] then
    failwith \"A matching P-384 signing key is required.\"

let data = File.ReadAllBytes(args[2])
let signature = p384Key.SignData(data, HashAlgorithmName.SHA384, DSASignatureFormat.IeeeP1363FixedFieldConcatenation)
File.WriteAllText(\"SHA256SUMS.p384\", Convert.ToBase64String(signature))

data
|> SHA256.HashData
|> uint256
|> wasabiPrivateKey.Sign
|> _.ToDER()
|> Convert.ToBase64String
|> Console.WriteLine
" > signer.fsx
dotnet fsi signer.fsx SHA256SUMS.asc "$P384_PUBKEY" > SHA256SUMS.wasabisig
rm signer.fsx

popd || exit
fi

if [ "$RELEASE_NOTE" = "yes" ]; then
  sed -e "s/{version}/$VERSION/g" \
      -e "/{highlights}/r ./WalletWasabi/Announcements/ReleaseHighlights.md" \
      -e "/{highlights}/d" \
      ./Contrib/ReleaseTemplate.md
fi
