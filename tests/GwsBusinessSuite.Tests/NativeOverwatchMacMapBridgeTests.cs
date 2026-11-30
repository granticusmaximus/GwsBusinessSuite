using System.Text.RegularExpressions;
using FluentAssertions;
using GwsBusinessSuite.Application.Overwatch;

namespace GwsBusinessSuite.Tests;

public sealed class NativeOverwatchMacMapBridgeTests
{
    private static readonly string RepoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../.."));

    [Fact]
    public void MacAdapter_ShouldForwardEveryRendererContractOperation()
    {
        var script = File.ReadAllText(Path.Combine(RepoRoot, "src/GwsBusinessSuite.Web/wwwroot/js/tactical-globe.js"));
        var block = Regex.Match(script, @"const nativeOperations = new Set\(\[(?<operations>[\s\S]*?)\]\);");
        block.Success.Should().BeTrue();
        var forwarded = Regex.Matches(block.Groups["operations"].Value, @"'(?<operation>(?:set|clear|focus|split)[A-Z]\w*)'")
            .Select(match => match.Groups["operation"].Value)
            .ToHashSet(StringComparer.Ordinal);

        forwarded.Should().BeSupersetOf(NativeOverwatchOperations.All,
            "the Mac renderer must not silently drop a layer supported by the web renderer contract");
        script.Should().Contain("postNative('mapTap'");
    }

    [Fact]
    public void MacApp_ShouldUseMapKitInsteadOfShaderInterception()
    {
        var bootstrap = File.ReadAllText(Path.Combine(RepoRoot,
            "src/GwsBusinessSuite.App/Platforms/MacCatalyst/MacWebViewCompatibility.cs"));
        var bridge = File.ReadAllText(Path.Combine(RepoRoot,
            "src/GwsBusinessSuite.App/Platforms/MacCatalyst/MacNativeOverwatchBridge.cs"));

        bootstrap.Should().Contain("MacNativeOverwatchBridge.Attach(webView)");
        bootstrap.Should().NotContain("shaderSource");
        bootstrap.Should().NotContain("gwsRendererDiagnostics");
        bridge.Should().Contain("MKMapView");
        bridge.Should().Contain("new MKAnnotationView(annotation, \"gws-disc\")");
        bridge.Should().Contain("MKPolyline");
        bridge.Should().Contain("MKPolygon");
        bridge.Should().Contain("ClusteringIdentifier");
        bridge.Should().Contain("window.gwsNativeOverwatch");
        bridge.Should().Contain("case \"startPickPoint\"");
        bridge.Should().Contain("case \"mapTap\"");
        bridge.Should().Contain("_map.ConvertPoint(point, _map)");
        bridge.Should().Contain("if (HitTest(point) is { } view)").And.Contain("Activate(view.Annotation);");
        bridge.Should().Contain("case \"setThreeD\"");
        bridge.Should().Contain("MKMapType.HybridFlyover");
    }

    [Fact]
    public void MacAdapter_ShouldScaleTheViewportIntoNativeCoordinates_AndForwardZoomControls()
    {
        var script = File.ReadAllText(Path.Combine(RepoRoot, "src/GwsBusinessSuite.Web/wwwroot/js/tactical-globe.js"));
        var page = File.ReadAllText(Path.Combine(RepoRoot,
            "src/GwsBusinessSuite.Web/Components/Pages/BusinessSuite/OverwatchGrid.razor"));
        var bridge = File.ReadAllText(Path.Combine(RepoRoot,
            "src/GwsBusinessSuite.App/Platforms/MacCatalyst/MacNativeOverwatchBridge.cs"));

        script.Should().Contain("rect.width, rect.height, window.innerWidth, window.innerHeight");
        page.Should().Contain("aria-label=\"Zoom in\"").And.Contain("aria-label=\"Zoom out\"");
        bridge.Should().Contain("webView.Bounds.Width / viewportWidth");
        bridge.Should().Contain("webView.Bounds.Height / viewportHeight");
        bridge.Should().Contain("webView.Frame.X + x * scaleX");
        bridge.Should().Contain("case \"zoom\": Zoom(arguments); return;");
        bridge.Should().Contain("_map.SetRegion(region, true)");
    }

    [Fact]
    public void MacAdapter_ShouldSelectNativeModeBeforeWebKitPublishesTheMessageHandler()
    {
        var script = File.ReadAllText(Path.Combine(RepoRoot, "src/GwsBusinessSuite.Web/wwwroot/js/tactical-globe.js"));

        script.Should().Contain("if (window.__gwsMacCatalystWebView === true && macUsesNativeMap()) {");
        script.Should().NotContain("&& window.webkit.messageHandlers.gwsNativeOverwatch) {");
        script.Should().Contain("const waitForNativeHandler = function ()");
        script.Should().Contain("await waitForNativeHandler();");
        script.Should().Contain("The native Overwatch renderer did not become ready.");
    }

    [Fact]
    public void MacAdapter_ShouldMakeTheRootWebSurfacesTransparentAboveMapKit()
    {
        var script = File.ReadAllText(Path.Combine(RepoRoot, "src/GwsBusinessSuite.Web/wwwroot/js/tactical-globe.js"));
        var bridge = File.ReadAllText(Path.Combine(RepoRoot,
            "src/GwsBusinessSuite.App/Platforms/MacCatalyst/MacNativeOverwatchBridge.cs"));

        script.Should().Contain("document.documentElement.style.setProperty('background-color', 'transparent', 'important')");
        script.Should().Contain("document.body.style.setProperty('background-color', 'transparent', 'important')");
        bridge.Should().Contain("document.documentElement.style.setProperty('background-color','transparent','important')");
        bridge.Should().Contain("document.body.style.setProperty('background-color','transparent','important')");
        bridge.Should().Contain("webView.Opaque = false");
    }

    [Fact]
    public void NativeMap_ShouldBatchLargePinAndOverlayUpdates()
    {
        var bridge = File.ReadAllText(Path.Combine(RepoRoot,
            "src/GwsBusinessSuite.App/Platforms/MacCatalyst/MacNativeOverwatchBridge.cs"));

        bridge.Should().Contain("_map.AddAnnotations(added.ToArray())");
        bridge.Should().Contain("_pendingLayers[layer] = (operation, arguments)");
        bridge.Should().Contain("if (!_scheduledLayers.Add(layer)) return;");
        bridge.Should().Contain("slow apply {operation}");
        bridge.Should().Contain("if (_signatures.TryGetValue(operation, out var last) && last == signature) return;");
        bridge.Should().Contain("if (previous.TryGetValue(key, out var kept) && kept is NativeAnnotation native")
            .And.Contain("NativeShapes.Marker(operation, native.Payload) == NativeShapes.Marker(operation, item)", "a pin whose symbol changes is replaced, since MapKit keeps the drawn view");
        bridge.Should().Contain("NativeShapes.Identity(operation, item)");
        bridge.Should().Contain("native.Update(item);", "a kept pin keeps its spot; one that moves is replaced (27-11-26)");
        bridge.Should().Contain("_annotationsByHandle.GetValueOrDefault(handle)");
        bridge.Should().Contain("_map.AddOverlays(overlays.ToArray())");
        bridge.Should().NotContain("_map.AddAnnotation(annotation)");
        bridge.Should().NotContain("_map.AddOverlay(overlay)");
        bridge.Should().Contain("style.Prominent ? MKFeatureDisplayPriority.DefaultHigh : MKFeatureDisplayPriority.DefaultLow");
        // 19-11-26: flat discs like the web's pins, centred on the point, in place of MapKit's balloons.
        bridge.Should().Contain("view.Image = Disc(style)")
            .And.Contain("clusterView.Image = CountDisc(")
            .And.NotContain("MKMarkerAnnotationView");
    }

    [Fact]
    public void NativeMap_ShouldOwnGesturesInThePage_AndApplyThemWithoutReFittingTheRegion()
    {
        var script = File.ReadAllText(Path.Combine(RepoRoot, "src/GwsBusinessSuite.Web/wwwroot/js/tactical-globe.js"));
        var bridge = File.ReadAllText(Path.Combine(RepoRoot,
            "src/GwsBusinessSuite.App/Platforms/MacCatalyst/MacNativeOverwatchBridge.cs"));
        var bootstrap = File.ReadAllText(Path.Combine(RepoRoot,
            "src/GwsBusinessSuite.App/Platforms/MacCatalyst/MacWebViewCompatibility.cs"));

        // One place forwards gestures (the page script, behaviour covered by the MacApp_ browser
        // tests); the app's injected script only marks the page, with no document-wide observer.
        bootstrap.Should().Contain("window.__gwsMacCatalystWebView = true;");
        bootstrap.Should().NotContain("new MutationObserver").And.NotContain("addEventListener(");
        script.Should().Contain("const NATIVE_DRAG_THRESHOLD_PX = 5;");
        script.Should().Contain("requestAnimationFrame(flush)");
        script.Should().Contain("postNative('zoomBy', [factor, nativePendingZoom.x, nativePendingZoom.y])");
        script.Should().Contain("container.dataset.gwsNativeAppNavigation !== 'true'", "older app builds keep their own forwarding");

        bridge.Should().Contain("case \"pan\": Pan(arguments); return;");
        bridge.Should().Contain("case \"zoomBy\": ZoomBy(arguments); return;");
        bridge.Should().Contain("_map.SetCenterCoordinate(target, false)");
        bridge.Should().Contain("MKMapCamera.CameraLookingAtCenterCoordinate(center, distance, camera.Pitch, camera.Heading)");
        bridge.Should().Contain("Task.Delay(250, cancellationToken)");
        bridge.Should().Contain("if (!cancellationToken.IsCancellationRequested) RegroupVisiblePins();");
        bridge.Should().Contain("owner.RegionDidChange(mapView.Region)");
    }

    [Fact]
    public void NativeMap_ShouldHitTestDrawnMarkers_ExpandClusters_AndReopenTheSamePin()
    {
        var bridge = File.ReadAllText(Path.Combine(RepoRoot,
            "src/GwsBusinessSuite.App/Platforms/MacCatalyst/MacNativeOverwatchBridge.cs"));

        bridge.Should().Contain("var frame = view.ConvertRectToView(view.Bounds, _map);")
            .And.Contain("if (frame.Contains(point))")
            .And.Contain("NativeOverwatchOperations.Selectable.Contains(pin.Operation)");
        bridge.Should().Contain("_map.ShowAnnotations(members, true)")
            .And.Contain("annotation is MKClusterAnnotation cluster")
            .And.Contain("CountDisc((int)ClusterCount(annotation))");
        // MapKit can hand a cluster over as a plain IMKAnnotation wrapper; a bare type check missed
        // it, so clusters drew red ("7", "+6 more") and ignored clicks (12-11-26).
        bridge.Should().Contain("native.IsKindOfClass(ClusterClass)")
            .And.Contain("ValueForKey(new NSString(\"memberAnnotations\"))")
            .And.Contain("if (ClusterMembers(target) is { } members)")
            .And.Contain("if (IsCluster(annotation))")
            // The wrapper isn't an NSObject, only a native handle: the first fix checked `is NSObject`.
            .And.Contain("annotation is ObjCRuntime.INativeObject wrapper")
            .And.Contain("ObjCRuntime.Runtime.GetNSObject(wrapper.Handle)")
            .And.Contain("no pin within reach{why}")
            // A miss beside a drawn marker, and any failure, also reach the server's log through the
            // page (logging plan, 12-11-26); a click on open map stays local.
            .And.Contain("if (distance <= MissedPinReach) Report(line); else MapLog(line);")
            .And.Contain("window.gwsClientLog && window.gwsClientLog.report({json})")
            .And.Contain("origin = \"mac-app\", kind = \"native\"");
        bridge.Should().Contain("window.gwsNativeOverwatch && window.gwsNativeOverwatch.selected({json})")
            .And.Contain("mapView.DeselectAnnotation(annotation, false)")
            .And.Contain("view.CanShowCallout = false")
            .And.NotContain("_map.SelectAnnotation(");
        // A pile that zooming can't split (news at one city) goes to the page as a list, members
        // matched to our pins by native handle; every click outcome is logged (12-11-26).
        bridge.Should().Contain("var pins = members.Select(Resolve).OfType<NativeAnnotation>().Where(IsSelectable).ToList();")
            .And.Contain("native.selectedMany(group)")
            .And.Contain("_annotationsByHandle.GetValueOrDefault(handle)")
            .And.Contain("gws-overwatch-map.log")
            .And.Contain("Report($\"{operation} failed:")
            // Radar (12-11-26): the Mac app drew none. The latest frame, worldwide under the US layer,
            // stretched past each source's last zoom.
            .And.Contain("case \"setRadarTimeline\": SetRadarTimeline(arguments); return;")
            .And.Contain("new StretchedTileOverlay(_radarGlobal, 7)")
            .And.Contain("MKTileOverlay tiles => new MKTileOverlayRenderer(tiles)");
    }

    [Fact]
    public void NativeSelection_ShouldRouteExactlyTheSelectableLayers()
    {
        var script = File.ReadAllText(Path.Combine(RepoRoot, "src/GwsBusinessSuite.Web/wwwroot/js/tactical-globe.js"));
        var block = Regex.Match(script, @"const nativeSelectionHandlers = \{(?<body>[\s\S]*?)\n        \};");
        block.Success.Should().BeTrue();
        var routed = Regex.Matches(block.Groups["body"].Value, @"^\s{12}(?<operation>set[A-Z]\w*):", RegexOptions.Multiline)
            .Select(match => match.Groups["operation"].Value)
            .ToHashSet(StringComparer.Ordinal);

        routed.Should().BeEquivalentTo(NativeOverwatchOperations.Selectable);
        NativeOverwatchOperations.All.Should().Contain(NativeOverwatchOperations.Selectable);
    }

    // 27-11-26, found by the Overwatch visual tour: turning 3D on during a fly-to stopped the flight
    // halfway, and 3D (a configuration switch then) showed Apple's shop and landmark pins.
    [Fact]
    public void MacMap_3D_ShouldFinishTheFlight_AndHideApplesPlaces()
    {
        var bridge = File.ReadAllText(Path.Combine(RepoRoot, "src/GwsBusinessSuite.App/Platforms/MacCatalyst/MacNativeOverwatchBridge.cs"));
        var threeD = bridge[bridge.IndexOf("private void SetThreeD(", StringComparison.Ordinal)..bridge.IndexOf("private void MapTap(", StringComparison.Ordinal)];
        threeD.Should().Contain("var (centre, distance) = _flyTarget ?? (_map.CenterCoordinate, camera.CenterCoordinateDistance);")
            .And.NotContain("PreferredConfiguration", "3D only tilts the camera, so the map's own filter keeps Apple's places hidden");
        bridge.Should().Contain("_map.PointOfInterestFilter = MKPointOfInterestFilter.FilterExcludingAllCategories;");
        bridge.Should().Contain("_flyTarget = (new CLLocationCoordinate2D(latitude, longitude), height);")
            .And.Contain("owner.ArrivedIfFlying();");
    }

    // The Mac look (26-11-26): a fly-to puts the Apple map's camera at the height the page asked for,
    // like the web globe; the old span of height / 55,000 degrees showed four times the area.
    [Fact]
    public void MacMap_ShouldFlyToTheRequestedHeight_LikeTheWebGlobe()
    {
        var bridge = File.ReadAllText(Path.Combine(RepoRoot, "src/GwsBusinessSuite.App/Platforms/MacCatalyst/MacNativeOverwatchBridge.cs"));
        var flyTo = bridge[bridge.IndexOf("private void FlyTo(", StringComparison.Ordinal)..bridge.IndexOf("private void FlyToBounds(", StringComparison.Ordinal)];
        flyTo.Should().Contain("MKMapCamera.CameraLookingAtCenterCoordinate(new CLLocationCoordinate2D(latitude, longitude), height, 0, _map.Camera.Heading)")
            .And.NotContain("/ 55_000");
    }

    // Night Ops phase 6 (20-11-26): the Apple map reports its camera to the page (stage chip, HUD
    // readout, night mode), throttled; dims itself at night from the shared values; and 3D is
    // Apple's realistic elevation, with contours and slope kept off the page.
    [Fact]
    public void MacMap_ShouldReportItsCamera_DimAtNight_AndUseRealisticElevationIn3D()
    {
        var script = File.ReadAllText(Path.Combine(RepoRoot, "src/GwsBusinessSuite.Web/wwwroot/js/tactical-globe.js"));
        var page = File.ReadAllText(Path.Combine(RepoRoot, "src/GwsBusinessSuite.Web/Components/Pages/BusinessSuite/OverwatchGrid.razor"));
        var bridge = File.ReadAllText(Path.Combine(RepoRoot, "src/GwsBusinessSuite.App/Platforms/MacCatalyst/MacNativeOverwatchBridge.cs"));

        bridge.Should().Contain("owner.ScheduleCameraReport();")
            .And.Contain("private const int CameraReportMilliseconds = 200;")
            .And.Contain("if (_cameraReportPending) return;")
            .And.Contain("window.gwsNativeOverwatch.camera({report})")
            .And.Contain("altitude = camera.CenterCoordinateDistance * Math.Cos(")
            .And.Contain("OverwatchMapLook.SunPosition(DateTimeOffset.UtcNow, centre.Latitude, centre.Longitude)")
            .And.Contain("OverwatchMapLook.Dim(OverwatchMapLook.Night(sun.Elevation))")
            .And.Contain("_map.AddSubview(_nightShade);")
            .And.Contain("UserInteractionEnabled = false")
            // 3D is the camera's tilt over Apple's hybrid flyover map: switching the map configuration
            // broke MapKit's pin index (crash in MKQuadTrie insert, 27-11-26).
            .And.NotContain("PreferredConfiguration")
            .And.Contain("(nfloat)(enabled ? ThreeDPitch : 0)")
            .And.Contain("case NativeOverwatchOperations.SetTerrainShading: return;")
            // Satellite (21-11-26): Apple's satellite map is always underneath; the look hides the holo overlays.
            .And.Contain("MapType = MKMapType.HybridFlyover,")
            .And.Contain("case NativeOverwatchOperations.SetLook: SetLook(arguments); return;")
            // A pin is never moved in place (27-11-26): from .NET, setting Coordinate on our subclass
            // didn't reach MapKit's pin index, a moved pin then couldn't be removed, and the next
            // AddAnnotations crashed in MKQuadTrie insert. A pin whose spot changes is replaced.
            .And.NotContain("override CLLocationCoordinate2D Coordinate")
            .And.Contain("&& native.Coordinate.Latitude == coordinate.Latitude && native.Coordinate.Longitude == coordinate.Longitude")
            .And.Contain("public void Update(Dictionary<string, object?> next)")
            .And.NotContain(") Coordinate = coordinate;")
            .And.Contain("private sealed class NativeAnnotation : MKPointAnnotation")
            .And.Contain("_holoShown = OverwatchMapLook.ShowsHolo(arguments.LastOrDefault() as string);")
            .And.Contain("_landRenderer.Alpha = !_holoShown || share >= 0.98 ? 0 : 1;");

        script.Should().Contain("camera: function (report) { showNativeCamera(report); },")
            .And.Contain("const stage = zoomStage(report.altitude);")
            .And.Contain("writeReadout(out, Math.round((report.heading + 360) % 360) % 360, Math.round(report.pitch), report.altitude, null, report.lat, report.lon);")
            .And.Contain("writeReadout(out, heading, tilt, height, ground, lat, lon);")
            .And.Contain("return Promise.resolve(on ? 'apple' : 'off');");
        page.Should().Contain("_threeDOnAppleMap = status == \"apple\";")
            .And.Contain("@if (_threeDOn && !_threeDOnAppleMap)");
    }
}
