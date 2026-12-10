Documentation
=============

Global Setup
-------------

UnitySSPathTracingURP supports:

- Deferred or Deferred+ (suggested) rendering path.

- Forward or Forward+ rendering path. (For OpenGL, please read [Forward path support](ForwardPathSupport.md))

Material Setup
-------------
In order to avoid double environment lighting, please disable Environment Reflection for all related materials:

 ![Disable_All_Materials_EnvironmentReflection](Images/Settings/Disable_All_Materials_EnvironmentReflection.png)

Details
-------------

For more details including custom quality settings, please see [PathTracingConfig.hlsl](../Shaders/PathTracingConfig.hlsl).
