import QtQuick
import QtQuick.Controls
import QtQuick.Layouts
import QtQuick.Dialogs

Page {
    id: page
    title: "Migration"

    property var providers: [
        { value: "gdrive",   name: "Google Drive" },
        { value: "onedrive", name: "OneDrive" },
        { value: "r2",       name: "Cloudflare R2" },
        { value: "s3",       name: "S3 Compatible" },
        { value: "folder",   name: "Folder / Local" }
    ]

    // UI phase: "config" | "progress" | "result"
    property string phase: "config"

    // Scan & identity state.
    property bool scanning: false
    property var sourceApps: []          // [{ appId, accountId }]
    property string validationText: ""
    property bool validationError: false

    property string srcAccountId: ""
    property string srcAccountLabel: ""
    property string dstAccountId: ""
    property string dstAccountLabel: ""
    property bool dstTargetVerified: false
    property bool targetAuthRunning: false
    property bool targetVerifying: false
    property string targetStatusText: ""
    property bool targetStatusError: false
    property string targetAuthUrl: ""

    property bool r2TargetHasSecret: false
    property bool s3TargetHasSecret: false

    // Captured parameters of the active/last migration run (for Retry / manual Switch).
    property string lastSrc: ""
    property string lastDst: ""
    property string lastSrcTokenPath: ""
    property string lastDstTokenPath: ""
    property string lastSrcLabel: ""
    property string lastDstLabel: ""
    property bool lastIsSameProvider: false

    // Progress state.
    property bool indeterminate: true
    property int progDone: 0
    property int progTotal: 0
    property string progStatus: ""
    property string progDetail: ""
    property bool cancelling: false

    // Result state.
    property var lastResult: null

    function providerLabel(key) {
        if (backend) return backend.providerLabel(key)
        return key
    }

    function srcKey() {
        return (sourceCombo.currentIndex >= 0 && sourceCombo.currentIndex < providers.length)
            ? providers[sourceCombo.currentIndex].value : ""
    }
    function dstKey() {
        return (destCombo.currentIndex >= 0 && destCombo.currentIndex < providers.length)
            ? providers[destCombo.currentIndex].value : ""
    }
    function isSameProvider() {
        var s = srcKey(), d = dstKey()
        return s !== "" && s === d
    }

    function setValidation(text, isError) {
        validationText = text
        validationError = isError
    }

    function setTargetStatus(text, isError) {
        targetStatusText = text
        targetStatusError = isError
    }

    function normalizePath(p) {
        var s = (p || "").trim()
        while (s.length > 1 && s.endsWith("/"))
            s = s.substring(0, s.length - 1)
        return s
    }

    function formatBytes(b) {
        if (b < 1024) return b + " B"
        if (b < 1024 * 1024) return (b / 1024.0).toFixed(1) + " KB"
        if (b < 1024 * 1024 * 1024) return (b / (1024.0 * 1024)).toFixed(1) + " MB"
        return (b / (1024.0 * 1024 * 1024)).toFixed(2) + " GB"
    }

    function hasSameAccountConflict() {
        return srcAccountId !== "" && dstAccountId !== "" && srcAccountId === dstAccountId
    }

    function canStartMigration() {
        var src = srcKey(), dst = dstKey()
        if (!src || !dst) return false
        if (scanning || sourceApps.length === 0) return false
        if (targetAuthRunning || targetVerifying) return false
        if (hasSameAccountConflict()) return false

        if (dst === "folder") return dstTargetVerified
        if (src === dst) return dstTargetVerified && srcAccountId !== "" && dstAccountId !== ""
        return true
    }

    function loadTargetR2Form() {
        if (!backend) return
        var c = backend.getMigrationTargetR2()
        destR2AccountIdField.text = c.account_id || ""
        destR2AccessKeyField.text = c.access_key_id || ""
        destR2BucketField.text = c.bucket || ""
        destR2KeyPrefixField.text = c.key_prefix || ""
        destR2EndpointField.text = c.endpoint || ""
        destR2SecretField.text = ""
        r2TargetHasSecret = c.has_secret === true
    }

    function loadTargetS3Form() {
        if (!backend) return
        var c = backend.getMigrationTargetS3()
        destS3EndpointField.text = c.endpoint || ""
        destS3AccessKeyField.text = c.access_key_id || ""
        destS3BucketField.text = c.bucket || ""
        destS3RegionField.text = c.region || ""
        destS3KeyPrefixField.text = c.key_prefix || ""
        destS3SignPayloadCheck.checked = c.sign_payload === true
        destS3InsecureHttpCheck.checked = c.allow_insecure_http === true
        destS3InsecureTlsCheck.checked = c.allow_insecure_tls === true
        destS3CaCertField.text = c.ca_cert_path || ""
        destS3SecretField.text = ""
        s3TargetHasSecret = c.has_secret === true
    }

    function updateFolderDestState() {
        var dstPath = normalizePath(destFolderField.text)
        if (!dstPath) {
            dstAccountId = ""
            dstAccountLabel = ""
            dstTargetVerified = false
            setTargetStatus("Select a destination folder.", false)
            return
        }
        dstAccountId = "folder:" + dstPath
        dstAccountLabel = dstPath
        if (srcKey() === "folder") {
            var srcPath = normalizePath(sourceFolderField.text)
            if (srcPath && srcPath === dstPath) {
                dstTargetVerified = false
                setTargetStatus("Source and destination cannot be the same folder.", true)
                return
            }
        }
        dstTargetVerified = true
        setTargetStatus("Destination ready: " + dstPath, false)
        reevaluateConflict()
    }

    function reevaluateConflict() {
        if (hasSameAccountConflict()) {
            var msg = (srcKey() === "folder" && dstKey() === "folder")
                ? "Source and destination cannot be the same folder."
                : "Destination is the same account as source. Choose a different account."
            if (isSameProvider())
                setTargetStatus(msg, true)
            else
                setValidation(msg, true)
        } else if (isSameProvider() && dstTargetVerified && dstAccountLabel !== "") {
            setTargetStatus("Destination ready: " + dstAccountLabel, false)
        }
    }

    Timer {
        id: scanDebounce
        interval: 150
        repeat: false
        onTriggered: page.runScan()
    }

    function validateAndScan() {
        var src = srcKey()
        var dst = dstKey()
        if (backend) backend.cancelMigrationQueries()
        scanning = false
        targetVerifying = false
        sourceApps = []
        srcAccountId = ""
        srcAccountLabel = ""
        dstAccountId = ""
        dstAccountLabel = ""
        dstTargetVerified = false
        targetAuthUrl = ""
        setTargetStatus("", false)
        setValidation("", false)

        if (!src || !dst) {
            scanDebounce.stop()
            return
        }

        var same = (src === dst)
        if (dst === "folder") {
            updateFolderDestState()
        } else if (same && (dst === "gdrive" || dst === "onedrive")) {
            if (backend && backend.hasMigrationStaging(dst)) {
                targetVerifying = true
                setTargetStatus("Verifying destination...", false)
                backend.fetchAccountInfo("dst", dst, backend.migrationStagingPath(dst))
            } else {
                setTargetStatus("Sign in to a destination account to migrate within the same provider.", false)
            }
        } else if (same && dst === "r2") {
            loadTargetR2Form()
            if (backend && backend.hasMigrationStaging("r2")) {
                targetVerifying = true
                setTargetStatus("Verifying destination...", false)
                backend.fetchAccountInfo("dst", "r2", backend.migrationStagingPath("r2"))
            }
        } else if (same && dst === "s3") {
            loadTargetS3Form()
            if (backend && backend.hasMigrationStaging("s3")) {
                targetVerifying = true
                setTargetStatus("Verifying destination...", false)
                backend.fetchAccountInfo("dst", "s3", backend.migrationStagingPath("s3"))
            }
        } else {
            // Cross-provider cloud migration uses configured destination credentials.
            dstTargetVerified = true
            if (backend) backend.fetchAccountInfo("dst", dst, "")
        }

        scanDebounce.restart()
    }

    function runScan() {
        var src = srcKey()
        if (!src || !backend) return
        if (src === "folder") {
            var p = normalizePath(sourceFolderField.text)
            if (!p) {
                setValidation("Select a source folder to scan.", false)
                return
            }
            backend.fetchAccountInfo("src", "folder", p)
            backend.scanProvider("folder", p)
        } else {
            backend.fetchAccountInfo("src", src, "")
            backend.scanProvider(src, "")
        }
    }

    function accountCount() {
        var seen = {}
        var n = 0
        for (var i = 0; i < sourceApps.length; i++) {
            var a = sourceApps[i].accountId
            if (a && !seen[a]) { seen[a] = true; n++ }
        }
        return n
    }

    FolderDialog {
        id: sourceFolderDialog
        title: "Select Source Folder"
        onAccepted: {
            var path = backend ? backend.urlToLocalPath(selectedFolder.toString()) : selectedFolder.toString()
            sourceFolderField.text = path
            page.validateAndScan()
        }
    }

    FolderDialog {
        id: destFolderDialog
        title: "Select Destination Folder"
        onAccepted: {
            var path = backend ? backend.urlToLocalPath(selectedFolder.toString()) : selectedFolder.toString()
            destFolderField.text = path
            page.updateFolderDestState()
        }
    }

    Dialog {
        id: switchAnywayDialog
        title: "Switch Active Account"
        modal: true
        anchors.centerIn: parent
        standardButtons: Dialog.Yes | Dialog.No
        Label {
            text: "Some files failed to migrate. Switch your active account to the destination anyway? Automatic retry from the previous account will no longer be available."
            wrapMode: Text.WordWrap
            width: Math.min(page.width - 80, 420)
        }
        onAccepted: {
            if (backend && backend.promoteMigrationTarget(page.lastDst, page.lastDstTokenPath, page.lastIsSameProvider)) {
                var r = Object.assign({}, page.lastResult)
                r.switched = true
                page.lastResult = r
            }
        }
    }

    Component.onCompleted: {
        var active = backend ? backend.activeProvider() : ""
        if (backend && backend.syncFolderPath)
            sourceFolderField.text = backend.syncFolderPath
        var effective = (active === "local") ? "folder" : active
        var srcIdx = 0
        for (var i = 0; i < providers.length; i++)
            if (providers[i].value === effective) { srcIdx = i; break }
        sourceCombo.currentIndex = srcIdx
        destCombo.currentIndex = (srcIdx === 0) ? 1 : 0
        validateAndScan()
    }

    Component.onDestruction: {
        if (backend) backend.cancelMigrationTargetOAuth()
    }

    Connections {
        target: backend

        function onMigrationScanStarted() {
            page.scanning = true
            page.sourceApps = []
        }

        function onMigrationScanFinished(apps, error) {
            page.scanning = false
            if (error && error.length > 0) {
                page.setValidation("Scan failed: " + error, true)
                page.sourceApps = []
                return
            }
            page.sourceApps = apps
            if (apps.length === 0)
                page.setValidation("No cloud data found on source provider.", true)
            else
                page.setValidation("", false)
            page.reevaluateConflict()
        }

        function onMigrationAccountInfoFinished(role, ok, accountId, accountLabel, error) {
            if (role === "src") {
                if (ok) {
                    page.srcAccountId = accountId
                    page.srcAccountLabel = accountLabel
                }
                page.reevaluateConflict()
                return
            }
            page.targetVerifying = false
            if (ok) {
                page.dstAccountId = accountId
                page.dstAccountLabel = accountLabel
                if (page.isSameProvider())
                    page.dstTargetVerified = true
            } else if (page.isSameProvider()) {
                page.dstAccountId = ""
                page.dstAccountLabel = ""
                page.dstTargetVerified = false
                page.setTargetStatus(error || "Failed to verify destination account.", true)
            }
            page.reevaluateConflict()
        }

        function onMigrationTargetAuthStatus(message) {
            page.setTargetStatus(message, false)
        }

        function onMigrationTargetBrowserFailed(url) {
            page.targetAuthUrl = url
            page.setTargetStatus("Could not open browser. Copy the URL below:", false)
        }

        function onMigrationTargetAuthFinished(provider, ok, error) {
            page.targetAuthRunning = false
            page.targetAuthUrl = ""
            if (!ok) {
                page.setTargetStatus("Sign-in failed: " + error, true)
                return
            }
            if (backend && provider === page.dstKey()) {
                page.targetVerifying = true
                page.setTargetStatus("Verifying destination...", false)
                backend.fetchAccountInfo("dst", provider, backend.migrationStagingPath(provider))
            }
        }

        function onMigrationTargetVerifyFinished(provider, ok, error) {
            if (provider !== page.dstKey()) return
            if (!ok) {
                page.targetVerifying = false
                page.dstTargetVerified = false
                page.setTargetStatus("Verification failed: " + error, true)
                return
            }
            if (backend) {
                if (provider === "r2") page.loadTargetR2Form()
                else if (provider === "s3") page.loadTargetS3Form()
                backend.fetchAccountInfo("dst", provider, backend.migrationStagingPath(provider))
            }
        }

        function onAppNamesResolved() {
            var tmp = page.sourceApps
            page.sourceApps = []
            page.sourceApps = tmp
        }

        function onMigrationStatus(message, done, total, found) {
            page.indeterminate = true
            page.progStatus = message
            var parts = []
            if (total > 0) parts.push("Account " + Math.max(done, 0) + " / " + total)
            if (found > 0) parts.push(found + " file(s) found")
            page.progDetail = parts.join("  \u2022  ")
        }

        function onMigrationStarted(total) {
            page.indeterminate = false
            page.progTotal = total
            page.progDone = 0
        }

        function onMigrationProgress(done, total, file, totalBytes) {
            page.indeterminate = false
            page.progDone = done
            page.progTotal = total
            page.progStatus = done + " / " + total + " files"
            page.progDetail = file
        }

        function onMigrationFinished(result) {
            page.lastResult = result
            page.phase = "result"
        }
    }

    // ── Config phase ────────────────────────────────────────────────────
    ScrollView {
        anchors.fill: parent
        contentWidth: availableWidth
        visible: page.phase === "config"

        ColumnLayout {
            id: configColumn
            width: parent.width
            spacing: 12

            Item { height: 8 }

            Label {
                text: "Migrate Cloud Saves"
                font.pointSize: 16
                font.bold: true
                Layout.leftMargin: 20
            }

            Label {
                text: "Copy all your cloud saves from one provider or account to another. "
                    + "The destination becomes your active provider when the migration completes cleanly."
                wrapMode: Text.WordWrap
                Layout.fillWidth: true
                Layout.leftMargin: 20
                Layout.rightMargin: 20
                opacity: 0.7
            }

            // Active provider banner.
            Frame {
                Layout.fillWidth: true
                Layout.leftMargin: 20
                Layout.rightMargin: 20
                visible: backend && backend.providerName !== "" && backend.providerName !== "local"

                RowLayout {
                    width: parent.width
                    spacing: 8
                    Label { text: "Currently active:"; opacity: 0.7 }
                    Label {
                        text: backend ? page.providerLabel(backend.providerName) : ""
                        font.bold: true
                    }
                    Item { Layout.fillWidth: true }
                }
            }

            // Source & Destination selector card.
            Frame {
                Layout.fillWidth: true
                Layout.leftMargin: 20
                Layout.rightMargin: 20

                ColumnLayout {
                    width: parent.width
                    spacing: 12

                    RowLayout {
                        Layout.fillWidth: true
                        spacing: 12

                        ColumnLayout {
                            Layout.fillWidth: true
                            spacing: 4
                            Label { text: "From (source)"; font.bold: true }
                            ComboBox {
                                id: sourceCombo
                                Layout.fillWidth: true
                                enabled: !page.targetAuthRunning
                                model: providers.map(function(p) { return p.name })
                                onCurrentIndexChanged: page.validateAndScan()
                            }
                            Label {
                                text: page.srcAccountLabel
                                visible: page.srcAccountLabel !== ""
                                opacity: 0.7
                                font.pointSize: 9
                                elide: Text.ElideMiddle
                                Layout.fillWidth: true
                            }
                        }

                        Label {
                            text: "\u2192"
                            font.pointSize: 18
                            Layout.alignment: Qt.AlignTop
                            Layout.topMargin: 22
                        }

                        ColumnLayout {
                            Layout.fillWidth: true
                            spacing: 4
                            Label { text: "To (destination)"; font.bold: true }
                            ComboBox {
                                id: destCombo
                                Layout.fillWidth: true
                                enabled: !page.targetAuthRunning
                                model: providers.map(function(p) { return p.name })
                                onCurrentIndexChanged: page.validateAndScan()
                            }
                            Label {
                                text: page.dstAccountLabel
                                visible: page.dstAccountLabel !== ""
                                opacity: 0.7
                                font.pointSize: 9
                                elide: Text.ElideMiddle
                                Layout.fillWidth: true
                            }
                        }
                    }

                    Label {
                        text: page.validationText
                        visible: page.validationText !== ""
                        color: page.validationError ? "#E04040" : palette.text
                        opacity: page.validationError ? 1.0 : 0.7
                        wrapMode: Text.WordWrap
                        Layout.fillWidth: true
                    }
                }
            }

            // Source folder picker (when source is Folder / Local).
            Frame {
                visible: page.srcKey() === "folder"
                Layout.fillWidth: true
                Layout.leftMargin: 20
                Layout.rightMargin: 20

                ColumnLayout {
                    width: parent.width
                    spacing: 8
                    Label { text: "Source Folder"; font.bold: true }
                    RowLayout {
                        Layout.fillWidth: true
                        spacing: 8
                        TextField {
                            id: sourceFolderField
                            Layout.fillWidth: true
                            placeholderText: "/path/to/source/folder"
                            onEditingFinished: page.validateAndScan()
                        }
                        Button {
                            text: "Browse..."
                            onClicked: sourceFolderDialog.open()
                        }
                    }
                }
            }

            // Destination target setup (same-provider or Folder destination).
            Frame {
                visible: page.isSameProvider() || page.dstKey() === "folder"
                Layout.fillWidth: true
                Layout.leftMargin: 20
                Layout.rightMargin: 20

                ColumnLayout {
                    width: parent.width
                    spacing: 10

                    Label {
                        text: page.dstKey() === "folder" ? "Destination Folder" : "Destination Account"
                        font.bold: true
                    }

                    // Folder destination
                    RowLayout {
                        visible: page.dstKey() === "folder"
                        Layout.fillWidth: true
                        spacing: 8
                        TextField {
                            id: destFolderField
                            Layout.fillWidth: true
                            placeholderText: "/path/to/destination/folder"
                            onTextChanged: page.updateFolderDestState()
                        }
                        Button {
                            text: "Browse..."
                            onClicked: destFolderDialog.open()
                        }
                    }

                    // OAuth destination (Google Drive / OneDrive same-provider)
                    ColumnLayout {
                        visible: page.isSameProvider() && (page.dstKey() === "gdrive" || page.dstKey() === "onedrive")
                        Layout.fillWidth: true
                        spacing: 8

                        RowLayout {
                            spacing: 8
                            Button {
                                text: page.dstTargetVerified ? "Change Account" : "Sign in to Destination Account"
                                highlighted: !page.dstTargetVerified
                                enabled: !page.targetAuthRunning && !page.targetVerifying
                                onClicked: {
                                    page.targetAuthRunning = true
                                    page.setTargetStatus("Opening browser...", false)
                                    if (backend) backend.startMigrationTargetOAuth(page.dstKey())
                                }
                            }
                            Button {
                                text: "Cancel"
                                visible: page.targetAuthRunning
                                onClicked: {
                                    page.targetAuthRunning = false
                                    if (backend) backend.cancelMigrationTargetOAuth()
                                    page.setTargetStatus("Sign-in cancelled.", false)
                                }
                            }
                        }

                        RowLayout {
                            visible: page.targetAuthUrl !== ""
                            Layout.fillWidth: true
                            spacing: 8
                            TextField {
                                id: targetAuthUrlField
                                readOnly: true
                                selectByMouse: true
                                text: page.targetAuthUrl
                                Layout.fillWidth: true
                                font.pointSize: 8
                            }
                            Button {
                                text: "Copy"
                                onClicked: {
                                    targetAuthUrlField.selectAll()
                                    targetAuthUrlField.copy()
                                    targetAuthUrlField.deselect()
                                }
                            }
                        }
                    }

                    // R2 destination form (same-provider R2 -> R2)
                    ColumnLayout {
                        visible: page.isSameProvider() && page.dstKey() === "r2"
                        Layout.fillWidth: true
                        spacing: 8

                        function markDirty() { page.dstTargetVerified = false; page.dstAccountId = ""; page.dstAccountLabel = "" }

                        TextField { id: destR2AccountIdField; Layout.fillWidth: true; placeholderText: "Account ID (32-char hex)"; onTextEdited: parent.markDirty() }
                        TextField { id: destR2AccessKeyField; Layout.fillWidth: true; placeholderText: "Access Key ID"; onTextEdited: parent.markDirty() }
                        TextField {
                            id: destR2SecretField
                            Layout.fillWidth: true
                            echoMode: TextInput.Password
                            placeholderText: page.r2TargetHasSecret ? "Secret Access Key (leave blank to keep staged)" : "Secret Access Key"
                            onTextEdited: parent.markDirty()
                        }
                        TextField { id: destR2BucketField; Layout.fillWidth: true; placeholderText: "Bucket"; onTextEdited: parent.markDirty() }
                        TextField { id: destR2KeyPrefixField; Layout.fillWidth: true; placeholderText: "Key Prefix (optional)"; onTextEdited: parent.markDirty() }
                        TextField { id: destR2EndpointField; Layout.fillWidth: true; placeholderText: "Endpoint (optional)"; onTextEdited: parent.markDirty() }

                        Button {
                            text: page.targetVerifying ? "Verifying..." : "Save & Verify Destination"
                            highlighted: !page.dstTargetVerified
                            enabled: !page.targetVerifying
                            onClicked: {
                                page.targetVerifying = true
                                page.dstTargetVerified = false
                                page.setTargetStatus("Verifying destination...", false)
                                if (backend) {
                                    backend.saveAndVerifyMigrationTargetR2(
                                        destR2AccountIdField.text,
                                        destR2AccessKeyField.text,
                                        destR2SecretField.text,
                                        destR2BucketField.text,
                                        destR2KeyPrefixField.text,
                                        destR2EndpointField.text)
                                }
                            }
                        }
                    }

                    // S3 destination form (same-provider S3 -> S3)
                    ColumnLayout {
                        visible: page.isSameProvider() && page.dstKey() === "s3"
                        Layout.fillWidth: true
                        spacing: 8

                        function markDirty() { page.dstTargetVerified = false; page.dstAccountId = ""; page.dstAccountLabel = "" }

                        TextField { id: destS3EndpointField; Layout.fillWidth: true; placeholderText: "Endpoint (e.g. s3.us-east-1.amazonaws.com)"; onTextEdited: parent.markDirty() }
                        TextField { id: destS3AccessKeyField; Layout.fillWidth: true; placeholderText: "Access Key ID"; onTextEdited: parent.markDirty() }
                        TextField {
                            id: destS3SecretField
                            Layout.fillWidth: true
                            echoMode: TextInput.Password
                            placeholderText: page.s3TargetHasSecret ? "Secret Access Key (leave blank to keep staged)" : "Secret Access Key"
                            onTextEdited: parent.markDirty()
                        }
                        TextField { id: destS3BucketField; Layout.fillWidth: true; placeholderText: "Bucket"; onTextEdited: parent.markDirty() }
                        TextField { id: destS3RegionField; Layout.fillWidth: true; placeholderText: "Region (e.g. us-east-1)"; onTextEdited: parent.markDirty() }
                        TextField { id: destS3KeyPrefixField; Layout.fillWidth: true; placeholderText: "Key Prefix (optional)"; onTextEdited: parent.markDirty() }
                        CheckBox { id: destS3SignPayloadCheck; text: "Sign request payloads (SHA-256 body hash)"; onToggled: parent.markDirty() }
                        CheckBox { id: destS3InsecureHttpCheck; text: "Allow plain HTTP endpoints (insecure)"; onToggled: parent.markDirty() }
                        CheckBox { id: destS3InsecureTlsCheck; text: "Skip TLS certificate verification (insecure)"; onToggled: parent.markDirty() }
                        TextField { id: destS3CaCertField; Layout.fillWidth: true; placeholderText: "CA Certificate Path (optional)"; onTextEdited: parent.markDirty() }

                        Button {
                            text: page.targetVerifying ? "Verifying..." : "Save & Verify Destination"
                            highlighted: !page.dstTargetVerified
                            enabled: !page.targetVerifying
                            onClicked: {
                                page.targetVerifying = true
                                page.dstTargetVerified = false
                                page.setTargetStatus("Verifying destination...", false)
                                if (backend) {
                                    backend.saveAndVerifyMigrationTargetS3(
                                        destS3AccessKeyField.text,
                                        destS3SecretField.text,
                                        destS3BucketField.text,
                                        destS3EndpointField.text,
                                        destS3RegionField.text,
                                        destS3KeyPrefixField.text,
                                        destS3SignPayloadCheck.checked,
                                        destS3InsecureHttpCheck.checked,
                                        destS3InsecureTlsCheck.checked,
                                        destS3CaCertField.text)
                                }
                            }
                        }
                    }

                    Label {
                        text: page.targetStatusText
                        visible: page.targetStatusText !== ""
                        color: page.targetStatusError ? "#E04040" : palette.text
                        opacity: page.targetStatusError ? 1.0 : 0.75
                        wrapMode: Text.WordWrap
                        Layout.fillWidth: true
                    }
                }
            }

            // Scan loading.
            RowLayout {
                Layout.leftMargin: 20
                Layout.rightMargin: 20
                visible: page.scanning
                spacing: 8
                BusyIndicator { running: page.scanning; implicitWidth: 24; implicitHeight: 24 }
                Label { text: "Scanning " + page.providerLabel(page.srcKey()) + "..."; opacity: 0.7 }
            }

            // Source apps header.
            Label {
                visible: page.sourceApps.length > 0 && !page.scanning
                Layout.leftMargin: 20
                Layout.rightMargin: 20
                Layout.fillWidth: true
                wrapMode: Text.WordWrap
                text: {
                    var n = page.accountCount()
                    var base = page.sourceApps.length + " game(s) on " + page.providerLabel(page.srcKey())
                    if (n > 1) base = page.sourceApps.length + " game(s) across " + n + " accounts on " + page.providerLabel(page.srcKey())
                    return base + ":"
                }
                font.bold: true
            }

            // Scanned games list.
            Frame {
                visible: page.sourceApps.length > 0 && !page.scanning
                Layout.fillWidth: true
                Layout.leftMargin: 20
                Layout.rightMargin: 20
                padding: 4

                readonly property int rowHeight: 72
                readonly property int maxVisibleRows: 3

                Layout.preferredHeight: Math.min(page.sourceApps.length, maxVisibleRows) * rowHeight
                    + topPadding + bottomPadding

                ListView {
                    id: gamesList
                    anchors.fill: parent
                    clip: true
                    model: page.sourceApps
                    spacing: 0
                    boundsBehavior: Flickable.StopAtBounds
                    ScrollBar.vertical: ScrollBar { policy: ScrollBar.AsNeeded }

                    delegate: ItemDelegate {
                        width: gamesList.width
                        height: 72
                        hoverEnabled: false

                        RowLayout {
                            anchors.fill: parent
                            anchors.leftMargin: 8
                            anchors.rightMargin: 8
                            spacing: 12

                            Image {
                                source: backend ? backend.getAppHeaderUrl(parseInt(modelData.appId)) : ""
                                Layout.preferredWidth: 120
                                Layout.preferredHeight: 56
                                fillMode: Image.PreserveAspectFit
                                asynchronous: true

                                Rectangle {
                                    anchors.fill: parent
                                    color: Qt.rgba(0.5, 0.5, 0.5, 0.15)
                                    visible: parent.status !== Image.Ready
                                    radius: 2
                                    Label {
                                        anchors.centerIn: parent
                                        text: String(modelData.appId)
                                        opacity: 0.4
                                        font.pointSize: 9
                                    }
                                }
                            }

                            ColumnLayout {
                                Layout.fillWidth: true
                                Layout.maximumWidth: 450
                                spacing: 4
                                Label {
                                    text: backend ? backend.getAppName(parseInt(modelData.appId)) : ("App " + modelData.appId)
                                    font.bold: true
                                    elide: Text.ElideRight
                                    Layout.fillWidth: true
                                }
                                Label {
                                    text: "ID: " + modelData.appId
                                        + (modelData.accountId ? "  \u2022  Account: " + modelData.accountId : "")
                                    opacity: 0.7
                                }
                            }

                            Item { Layout.fillWidth: true }
                        }
                    }
                }
            }

            RowLayout {
                Layout.fillWidth: true
                Layout.leftMargin: 20
                Layout.rightMargin: 20
                Layout.topMargin: 8
                Layout.bottomMargin: 20

                Item { Layout.fillWidth: true }

                Button {
                    text: "Start Migration"
                    highlighted: true
                    enabled: page.canStartMigration()
                    onClicked: page.beginMigration()
                }
            }
        }
    }

    // ── Progress phase ──────────────────────────────────────────────────
    ColumnLayout {
        anchors.fill: parent
        anchors.margins: 20
        spacing: 16
        visible: page.phase === "progress"

        Item { Layout.fillHeight: true }

        Label {
            text: {
                var sName = page.providerLabel(page.lastSrc || page.srcKey())
                var dName = page.providerLabel(page.lastDst || page.dstKey())
                if (page.lastIsSameProvider && page.lastSrcLabel !== "" && page.lastDstLabel !== "")
                    return sName + " (" + page.lastSrcLabel + ")  \u2192  " + dName + " (" + page.lastDstLabel + ")"
                return sName + "  \u2192  " + dName
            }
            font.pointSize: 15
            font.bold: true
            wrapMode: Text.WordWrap
            horizontalAlignment: Text.AlignHCenter
            Layout.fillWidth: true
        }

        ProgressBar {
            Layout.fillWidth: true
            indeterminate: page.indeterminate
            from: 0
            to: page.progTotal > 0 ? page.progTotal : 1
            value: Math.min(page.progDone, page.progTotal)
        }

        Label {
            text: page.progStatus
            Layout.alignment: Qt.AlignHCenter
            wrapMode: Text.WordWrap
            Layout.fillWidth: true
            horizontalAlignment: Text.AlignHCenter
        }

        Label {
            text: page.progDetail
            visible: page.progDetail !== ""
            opacity: 0.6
            elide: Text.ElideMiddle
            Layout.fillWidth: true
            horizontalAlignment: Text.AlignHCenter
        }

        Item { Layout.fillHeight: true }

        Button {
            text: page.cancelling ? "Cancelling..." : "Cancel"
            enabled: !page.cancelling
            Layout.alignment: Qt.AlignHCenter
            onClicked: {
                page.cancelling = true
                if (backend) backend.cancelMigration()
            }
        }
    }

    // ── Result phase ────────────────────────────────────────────────────
    ColumnLayout {
        id: resultLayout
        anchors.fill: parent
        anchors.margins: 20
        spacing: 16
        visible: page.phase === "result"

        Item { Layout.fillHeight: true }

        property var r: page.lastResult ? page.lastResult : ({})
        property bool cancelled: r.cancelled === true
        property bool hasError: r.error !== undefined && r.error !== ""
        property bool hasFailed: (r.failed ? r.failed : 0) > 0
        property bool isSame: r.isSameProvider === true

        Frame {
            id: resultBox
            Layout.fillWidth: true

            property color accent: resultLayout.cancelled || resultLayout.hasFailed
                ? "#C88A2C"
                : (resultLayout.hasError ? "#C43B3B" : "transparent")
            property bool tinted: resultLayout.cancelled || resultLayout.hasFailed || resultLayout.hasError

            background: Rectangle {
                color: resultBox.tinted
                    ? Qt.rgba(resultBox.accent.r, resultBox.accent.g, resultBox.accent.b, 0.16)
                    : "transparent"
                border.color: resultBox.tinted
                    ? Qt.rgba(resultBox.accent.r, resultBox.accent.g, resultBox.accent.b, 0.5)
                    : Qt.rgba(palette.text.r, palette.text.g, palette.text.b, 0.2)
                border.width: 1
                radius: 6
            }

            ColumnLayout {
                width: parent.width
                spacing: 8

                Label {
                    text: {
                        var p = resultLayout
                        if (p.cancelled) return "Migration cancelled"
                        if (p.hasError) return "Migration failed"
                        if (p.hasFailed) return "Completed with errors"
                        return "Migration complete"
                    }
                    font.pointSize: 14
                    font.bold: true
                }

                Label {
                    Layout.fillWidth: true
                    wrapMode: Text.WordWrap
                    text: {
                        var p = resultLayout
                        var r = p.r
                        if (p.cancelled)
                            return "Cancelled after migrating " + (r.migrated ? r.migrated : 0) + " file(s)."
                        if (p.hasError)
                            return r.error
                        var s = "Migrated: " + (r.migrated ? r.migrated : 0)
                              + "  |  Skipped: " + (r.skipped ? r.skipped : 0)
                        if (p.hasFailed) s += "  |  Failed: " + r.failed
                        s += "\nTotal transferred: " + page.formatBytes(r.totalBytes ? r.totalBytes : 0)
                        if (p.hasFailed && r.lastError) s += "\nLast error: " + r.lastError
                        if (p.hasFailed && p.isSame && r.switched !== true)
                            s += "\n\nActive account kept unchanged so you can retry failed files."
                        return s
                    }
                }

                Label {
                    Layout.fillWidth: true
                    wrapMode: Text.WordWrap
                    visible: resultLayout.r.switched === true
                    opacity: 0.85
                    text: {
                        var label = page.providerLabel(page.lastDst || page.dstKey())
                        if (page.lastIsSameProvider && page.lastDstLabel !== "")
                            label += " (" + page.lastDstLabel + ")"
                        return "Now using " + label + " as your active provider.\nIf Steam is running, restart Steam to use the new account."
                    }
                }
            }
        }

        Item { Layout.fillHeight: true }

        RowLayout {
            Layout.fillWidth: true
            spacing: 8
            Item { Layout.fillWidth: true }

            Button {
                text: "Switch to Destination Account"
                visible: resultLayout.hasFailed && !resultLayout.hasError &&
                         resultLayout.isSame && resultLayout.r.switched !== true &&
                         ((resultLayout.r.migrated || 0) > 0 || (resultLayout.r.skipped || 0) > 0)
                onClicked: switchAnywayDialog.open()
            }

            Button {
                text: "Retry"
                visible: resultLayout.hasFailed && !resultLayout.hasError && resultLayout.r.switched !== true
                onClicked: page.runMigration(page.lastSrc, page.lastDst,
                    page.lastSrcTokenPath, page.lastDstTokenPath,
                    page.lastIsSameProvider, page.lastSrcLabel, page.lastDstLabel)
            }

            Button {
                text: "Back"
                highlighted: true
                onClicked: {
                    page.phase = "config"
                    page.setValidation("", false)
                    page.validateAndScan()
                }
            }
        }
    }

    // ── Actions ─────────────────────────────────────────────────────────
    function beginMigration() {
        var src = srcKey()
        var dst = dstKey()
        if (!src || !dst || !backend) return

        var same = (src === dst)
        var srcTok = (src === "folder") ? normalizePath(sourceFolderField.text) : ""
        var dstTok = (dst === "folder")
            ? normalizePath(destFolderField.text)
            : (same ? backend.migrationStagingPath(dst) : "")

        runMigration(src, dst, srcTok, dstTok, same, srcAccountLabel, dstAccountLabel)
    }

    function runMigration(src, dst, srcTok, dstTok, same, sLabel, dLabel) {
        if (!backend) return

        var s = backend.checkProviderCredentials(src, srcTok)
        if (!s.ok) {
            phase = "config"
            setValidation("Source (" + providerLabel(src) + "): " + s.message, true)
            return
        }
        var d = backend.checkProviderCredentials(dst, dstTok)
        if (!d.ok) {
            phase = "config"
            setValidation("Destination (" + providerLabel(dst) + "): " + d.message, true)
            return
        }

        lastSrc = src
        lastDst = dst
        lastSrcTokenPath = srcTok
        lastDstTokenPath = dstTok
        lastIsSameProvider = same
        lastSrcLabel = sLabel
        lastDstLabel = dLabel

        indeterminate = true
        progDone = 0
        progTotal = 0
        progStatus = "Starting..."
        progDetail = ""
        cancelling = false
        lastResult = null
        phase = "progress"

        backend.startMigration(src, dst, srcTok, dstTok)
    }
}
