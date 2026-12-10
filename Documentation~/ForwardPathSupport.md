OpenGL Platforms Extra Setup
-------------

By default, the GBuffer pass of URP shader ignores all OpenGL platforms. The modified copy of URP shader is (URP) version related, which means it cannot be included in this repository.

- Right-click URP's "Lit.shader" in the package folder and open the path in File Explorer.

 ![CustomLitShaderForGL_01](Images/OpenGL/CustomLitForGL_01.jpg)

- Copy the shader to your project's Asset folder so that it's editable.

 ![CustomLitShaderForGL_02](Images/OpenGL/CustomLitForGL_02.jpg)

- Open the copied shader and change the name to make it easier to recognize in the inspector. (For URP shader graphs, click the "Copy Shader" button)

 ![CustomLitShaderForGL_03](Images/OpenGL/CustomLitForGL_03.jpg)

- Delete **all lines** with **"#pragma target 4.5"** or **"#pragma exclude_renderers gles gles3 glcore"**.

 ![CustomLitShaderForGL_04](Images/OpenGL/CustomLitForGL_04.jpg)

- Change the materials' shader to the modified shader.
