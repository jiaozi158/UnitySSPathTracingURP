UnitySSPathTracingURP
=============

Screen Space Path Tracing for Unity's URP (Universal Render Pipeline).

For Unity versions older than **6.3 (URP 17.3)**, please use the [`legacy`](https://github.com/jiaozi158/UnitySSPathTracingURP/tree/legacy) branch.


**Supported Rendering Backends:**
- Pixel Shader (screen-space tracing only)
- Compute Shader on Unity 6.7+ (with [Unified Ray Tracing](https://docs.unity3d.com/Packages/com.unity.render-pipelines.core@17.7/manual/UnifiedRayTracing/unified-ray-tracing-api.html) fallback)

**Please read the Documentation and Requirements before using this repository.**

Screenshots
------------

Cottage Kitchen

 ![CottageKitchen](Documentation~/Images/Others/CottageKitchen.jpg)

Original Cornell Box

 ![OriginalCornellBox](Documentation~/Images/Others/OriginalCornellBox.jpg)

[Classroom](https://www.blender.org/download/demo-files/) by Christophe Seux (CC0)

 ![Classroom](Documentation~/Images/Others/Classroom.jpg)

[Stormtrooper Star Wars VII](https://www.blendswap.com/blend/13953) by ScottGraham (CC-BY-3.0)

 ![StormTrooper](Documentation~/Images/Others/StormTrooper.jpg)

Refraction (Lit by emission)

 ![Refraction](Documentation~/Images/Others/Refraction.jpg)

Installation
------------
- Please refer to [Unity's documentation page](https://docs.unity3d.com/Manual/upm-ui-giturl.html).
- Open the **Package Manager** and select **Add package from git URL** from the add menu.
- Enter **https://github.com/jiaozi158/UnitySSPathTracingURP.git** to install this package.
- If Unity could not find **git**, consider installing it [here](https://git-scm.com/downloads).
- Add the **Screen Space Path Tracing** renderer feature into the active URP renderer.
- Add the **Lighting/Path Tracing (URP)** override to the scene's Volume.

Documentation
------------
[Here](Documentation~/Documentation.md).

Requirements
------------
**Pixel Shader Backend:**
- Unity 6.3 and URP 17.3 or above.
- Any rendering path ([OpenGL needs extra setup](Documentation~/ForwardPathSupport.md)).
- Multiple Render Targets support (at least OpenGL ES 3.0 or equivalent).

**Compute Shader Backend:**
- Unity 6.7 and URP 17.7 or above.
- Forward+ or Deferred+ rendering path.
- Compute Shader support (excludes OpenGL, WebGPU, and Switch 1).

**Tips:**
- Lower the Render Scale (e.g. `0.5`) on mobile devices and use an upscaler (e.g. FSR 1.0) to reduce performance cost.
- Use the `"Refraction Lit"` shader graph to render screen space path traced refraction.
- For better performance, limit the Ray Tracing Fallback `Layer Mask` to large or important lighting-contributing objects.
- Cameras with MSAA are currently not supported.

License
------------
MIT ![MIT License](https://img.shields.io/badge/license-MIT-blue.svg?style=flat)

References
------------
[Three-Eyed-Games GPU-Ray-Tracing-in-Unity](http://three-eyed-games.com/2018/05/03/gpu-ray-tracing-in-unity-part-1/)

[Introduction to Path Tracing - Marc Sunet](https://shellblade.net/files/slides/path-tracing.pdf)

Please see [PathTracing.hlsl](Shaders/PathTracing.hlsl).
