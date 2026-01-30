using System.Collections.Generic;
using UnityEngine.UI;
using UnityEngine;
using UnityEngine.Rendering;
using System;

#if UNITY_RENDER_PIPELINE_UNIVERSAL
    using UnityEngine.Rendering.Universal;
#endif

#if UNITY_RENDER_PIPELINE_HD
    using UnityEngine.Rendering.HighDefinition;
#endif

namespace USS.LightDetection
{
    public class LightLevelDetection : MonoBehaviour
    {
        public enum LightDetectionMethod { FloorRenderTexture, Raycasts, SkyRenderTexture, Mixed, FloorOverride }

        [SerializeField, Tooltip("The method used for detecting the light level.\n\nFloorRenderTexture: Looks at the floor under the actor with a secondary camera and averages the color and if it is bright enough, it considers that lit up. Very clean and performant way to do it if you can keep track of the min/max necessary color for shade vs light\n\nRaycasts: Shoots raycasts from the light detection points to each nearby light checking to see if there is something blocking the light. Only works perfectly if shadowing objects have collisions that match the mesh that is casting shadow.\n\nSkyRenderTexture: Uses a secondary camera and looks towards ONLY the sun to see if there is something blocking the light. Doesn't run into the collision problems raycast does but only accounts for the sun.\n\nMixed: Combines Raycasts and SkyRenderTexture. Uses Raycasts for all lights except the sun. This is really strong for specific projects where the sun is expected to be blocked by things with inaccurate colliders but other lights only need simple raycasts.\n\nFloor Override: Uses the floor render min and max first and if it falls between these, uses raycast math for the rest. Good for complex or moving grounds that would confuse floor render.")]
        public LightDetectionMethod lightDetectionMethod = LightDetectionMethod.FloorRenderTexture;

        [SerializeField, Tooltip("The Camera used for both the SkyRenderTexture method and FloorRenderTexture methods.\n\nDoes not need to be set if using Raycasts method.")]
        private Camera lightDetectionCam;

        [Range(0f, 1f), Tooltip("The current light level from 0 (completely shadowed) to 1 (completely in the light). Only serialized for easy testing and debugging.")]
        public float currentLightLevel;

        [SerializeField, Tooltip("List of spots to check light level on the actor.\n\nUseful to make players partially lit up so if you have a point on the chest and a point on the legs and only the chest is in the sun, the full player will have a 0.5 light level.")]
        private List<Transform> raycastPoints;

        [Tooltip("The lights to check this frame.\n\nAt start, this should only be the directional lights (the sun) as other lights should add themselves to the list when the player is close to them.")]
        public List<StealthLight> lightsToCheck;

        [SerializeField, Tooltip("How far should raycasts check for directional light detection (the sun).\n\nKeeping this small is a very small optimization so dont worry if you need to make this quite large for things like far away mountains.")]
        private float DirectionalLightCastDistance = 100f;

        [SerializeField, Range(0.1f, 60f), Tooltip("How many times should we check the player's light level per second.\n\n 5-15 is usually plenty of detections a second for most use cases.")]
        private float lightDetectionsASecond = 10;

        [SerializeField, Tooltip("How quickly does a light's detection fall off at range.\n\nA higher number will make light falloff quicker. Does not apply to directional lights")]
        private float lightFallOffFactor = 1.5f;

        [SerializeField, Range(0f, 1f), Tooltip("How much is the sun's detection effected by the time of day (not including night as night is always 0 since the rays and camera will always get blocked).\n\nA higher number will make the sun's light detection effectiveness go down more as it gets closer to night.")]
        private float daylightFactor = 0.35f;

        [SerializeField, Tooltip("intensity from directional lights (the sun) necessary to hit a raycast origin point or camera on the player for it to be considered completely lit up.\n\nFor example, if the intensity of a directional light is 1 and this is set to 2, the player will never add above a light level of 0.5 from sunlight.")]
        private float directionalIntensityForDetection = 1f;

        [SerializeField, Tooltip("intensity from point lights necessary to hit a raycast origin point or camera on the player for it to be considered completely lit up.\n\nFor example, if the intensity of a point light is 1 and this is set to 2, the player will never add above a light level of 0.5 from that single point light.")]
        private float pointIntensityForDetection = 10f;

        [SerializeField, Tooltip("intensity from spot lights necessary to hit a raycast origin point or camera on the player for it to be considered completely lit up.\n\nFor example, if the intensity of a spot light is 1 and this is set to 2, the player will never add above a light level of 0.5 from that single spot light.")]
        private float spotIntensityForDetection = 250f;
        [SerializeField, Range(0.001f, 10f), Tooltip("The size of the secondary camera used to look at the sky or floor.")]
        private float RenderSize = 0.25f;

        [Range(0f, 1f), Tooltip("The max light, defined by the floorColor's (red+green+blue)/3, detected on the floor that is still considered fully in the shadow.\n\nOnly used for FloorRenderTexture method.")]
        public float floorFullyShadowedMax = 0.01f;

        [Range(0f, 1f), Tooltip("The min light, defined by the floorColor's (red+green+blue)/3, detected on the floor that is considered fully lit up.\n\nOnly used for FloorRenderTexture method.")]
        public float floorFullyLitMin = 0.5f;

        enum FloorRenderingResolution { Low, Default, High, VeryHigh }
        [SerializeField, Tooltip("The accuracy of the floor rendering. default or low is usually plenty but if you have a complex floor material you might need higher to have an accurate read. Go lower for better performance or simple materials.\n\nOnly used for FloorRenderTexture method.")]
        private FloorRenderingResolution textureRenderingRes = FloorRenderingResolution.Default;

        [SerializeField, Tooltip("Image that visualizes how much light is being detected. Black being shadowed (currentLightLevel close to 0) and yellow being lit up (currentLightLevel close to 1).")]
        private Image debugLightImg;
        [SerializeField, Tooltip("If true, the rays will be drawn if using raycast light detection method.")]
        private bool drawDebugLines = false;
        [SerializeField, Tooltip("If true, print out in console and show the current floor normalized level in inspector. Helpful for finding what the floorFullyShadowedMax and floorFullyLitMin should be set to for your material/light level needs.")]
        private bool showFloorColorLevel = false;
        [SerializeField, Tooltip("Current floor normalized level in inspector. Helpful for finding what the floorFullyShadowedMax and floorFullyLitMin should be set to for your material/light level needs.")]
        private float currentFloorColorLevel;

        // Timer keeping track of when we should detect light next.
        private float detectTimer = 0;
        // Time in seconds between detection calls.
        private float detectionCooldown;
        // How much each origin can add to the overall detection.
        private float individualLightDetectMult;
        // The output texture of the secondary camera.
        private RenderTexture camRenderTexture;

        /// <summary>
        /// Set up the secondary camera if using it 
        /// </summary>
        void Start()
        {
            detectionCooldown = 1.0f / lightDetectionsASecond;
            if (raycastPoints.Count > 0)
                individualLightDetectMult = 1.0f / raycastPoints.Count;
            if (lightDetectionMethod == LightDetectionMethod.SkyRenderTexture || lightDetectionMethod == LightDetectionMethod.Mixed)
            {
                lightDetectionCam.orthographicSize = RenderSize;
                lightDetectionCam.targetTexture.width = (int)Mathf.Pow(2, (int)textureRenderingRes + 5);
                lightDetectionCam.targetTexture.height = (int)Mathf.Pow(2, (int)textureRenderingRes + 5);
                lightDetectionCam.farClipPlane = DirectionalLightCastDistance;
                camRenderTexture = lightDetectionCam.targetTexture;
                camRenderTexture.useMipMap = true;
                camRenderTexture.autoGenerateMips = true;
#if UNITY_RENDER_PIPELINE_UNIVERSAL
                if (GraphicsSettings.currentRenderPipeline is UniversalRenderPipelineAsset)
                    lightDetectionCam.GetUniversalAdditionalCameraData().renderShadows = false;
#endif
#if UNITY_RENDER_PIPELINE_HD
                if (GraphicsSettings.currentRenderPipeline is HDRenderPipelineAsset)
                    lightDetectionCam.GetComponent<HDAdditionalCameraData>().renderShadows = false;
#endif
                // Built in does not have support for removing shadows on a single camera.
                // This causes a bit of a performance hit on sky and mixed methods compared to URP and HDRP.
            }
            else if (lightDetectionMethod == LightDetectionMethod.FloorRenderTexture || lightDetectionMethod == LightDetectionMethod.FloorOverride)
            {
                lightDetectionCam.orthographicSize = 0.4f;
                lightDetectionCam.farClipPlane = 5f;
                lightDetectionCam.targetTexture.width = (int)Mathf.Pow(2, (int)textureRenderingRes + 5);
                lightDetectionCam.targetTexture.height = (int)Mathf.Pow(2, (int)textureRenderingRes + 5);
                camRenderTexture = lightDetectionCam.targetTexture;
                camRenderTexture.useMipMap = true;
                camRenderTexture.autoGenerateMips = true;
                lightDetectionCam.transform.rotation = Quaternion.Euler(90f, 0f, 0f);
            }

            // Randomize the timer so if using multiple light detecting actors, they don't all check the light level at the same time.
            detectTimer = UnityEngine.Random.Range(0.0f, detectionCooldown);
        }

        /// <summary>
        /// Keep track of the timer and call the detection method.
        /// </summary>
        void Update()
        {
            detectTimer += Time.deltaTime;
            if (detectTimer >= detectionCooldown)
            {
                //Debug.DrawRay(transform.position, transform.up * 10, Color.red, detectionCooldown/2); // if you want a visual for when it is being called.
                detectTimer = 0.0f;
                if (lightDetectionMethod == LightDetectionMethod.FloorRenderTexture)
                    CamToFloor();
                else if (lightDetectionMethod == LightDetectionMethod.Raycasts)
                    CastToLights();
                else if (lightDetectionMethod == LightDetectionMethod.SkyRenderTexture)
                    CamToSun();
                else if (lightDetectionMethod == LightDetectionMethod.Mixed)
                    MixedLightDetection();
                else if (lightDetectionMethod == LightDetectionMethod.FloorOverride)
                    FloorOverride();
                else
                    Debug.LogWarning($"Light Detection System: {lightDetectionMethod} is not an implemented light detection method. Did you add to the enum without adding the function call?");
            }
        }

        /// <summary>
        /// Looks at the ground and decide the current light based on the average color of the pixels.
        /// </summary>
        void CamToFloor()
        {
            lightDetectionCam.Render();
            // Request it async so we don't hold up the thread waiting for the gpu to render the camera.
            // mipmap automatically squashes our render into a 1x1 which effectively averages it.
            AsyncGPUReadback.Request(camRenderTexture, camRenderTexture.mipmapCount - 1, request =>
            {
                if (request.hasError)
                {
                    Debug.LogError("GPU readback error!");
                    return;
                }
                // Get our one pixel that is an average of the squashed pixels.
                var data = request.GetData<Color32>();
                Color32 pixel = data[0];

                // Turn our color into a float from 0-1 based on the saturation.
                Vector3 averageColor = new Vector3(pixel.r, pixel.g, pixel.b) / 255f;
                float normalizedColor = Mathf.Clamp01((averageColor.x + averageColor.y + averageColor.z) / 3f);

                // Compare our float to the manually setup shadow max and lit min.
                currentLightLevel = Mathf.Clamp01((normalizedColor - floorFullyShadowedMax) / (floorFullyLitMin - floorFullyShadowedMax));
                if (showFloorColorLevel)
                {
                    currentFloorColorLevel = normalizedColor;
                    Debug.Log($"Normalized Value: {currentFloorColorLevel}, Color: {averageColor}");
                }
                if (debugLightImg)
                    debugLightImg.color = new(currentLightLevel, currentLightLevel, 0);
            });
        }

        /// <summary>
        /// Makes raycasts to each light to check if we are blocked by something.
        /// </summary>
        void CastToLights()
        {
            if (lightsToCheck.Count == 0)
            {
                currentLightLevel = 0;
                return;
            }
            float newLightLevel = 0;
            foreach (StealthLight light in lightsToCheck)
            {
                newLightLevel += RaycastToLight(light);
                if (newLightLevel >= 1)
                {
                    newLightLevel = 1;
                    break;
                }
            }
            currentLightLevel = newLightLevel;
            if (debugLightImg)
                debugLightImg.color = new(currentLightLevel, currentLightLevel, 0);
        }

        /// <summary>
        /// Much like CamToFloor but we look up instead of down.
        /// </summary>
        public void CamToSun()
        {
            if (lightsToCheck.Count == 0)
            {
                Debug.LogWarning("Light Detection System: No Sun found in lights to check. It should be set manually as the first element.");
                currentLightLevel = 0f;
                if (debugLightImg)
                    debugLightImg.color = new Color(currentLightLevel, currentLightLevel, 0f);
                return;
            }
            // Turn the secondary camera to the sun and Render it.
            lightDetectionCam.transform.forward = -lightsToCheck[0].lit.transform.forward;
            RenderTheSun(result =>
            {
                currentLightLevel = result;
                if (debugLightImg)
                    debugLightImg.color = new Color(currentLightLevel, currentLightLevel, 0f);
            });
        }

        /// <summary>
        /// Combines Raycasts and CamToSun.
        /// Does Raycasts for every light besides the sun.
        /// </summary>
        void MixedLightDetection()
        {
            if (raycastPoints.Count == 0)
            {
                currentLightLevel = 0;
                return;
            }
            float newLightLevel = 0;
            // Raycasts to all the non directional lights.
            foreach (StealthLight light in lightsToCheck)
            {
                if (light.lit.type != LightType.Directional)
                    newLightLevel += RaycastToLight(light);
                if (newLightLevel >= 1)
                {
                    currentLightLevel = 1;
                    if (debugLightImg)
                        debugLightImg.color = new(currentLightLevel, currentLightLevel, 0);
                    return;
                }
            }
            // Turn the secondary camera to the sun and Render it.
            lightDetectionCam.transform.forward = -lightsToCheck[0].lit.transform.forward;
            RenderTheSun(level =>
            {
                newLightLevel += level;
                currentLightLevel = Mathf.Clamp01(newLightLevel);
                if (debugLightImg)
                    debugLightImg.color = new Color(currentLightLevel, currentLightLevel, 0f);
            });
        }

        void FloorOverride()
        {
            lightDetectionCam.Render();
            // Request it async so we don't hold up the thread waiting for the gpu to render the camera.
            // mipmap automatically squashes our render into a 1x1 which effectively averages it.
            AsyncGPUReadback.Request(camRenderTexture, camRenderTexture.mipmapCount - 1, request =>
            {
                if (request.hasError)
                {
                    Debug.LogError("GPU readback error!");
                    return;
                }
                // Get our one pixel that is an average of the squashed pixels.
                var data = request.GetData<Color32>();
                Color32 pixel = data[0];

                // Turn our color into a float from 0-1 based on the saturation.
                Vector3 averageColor = new Vector3(pixel.r, pixel.g, pixel.b) / 255f;
                float normalizedColor = Mathf.Clamp01((averageColor.x + averageColor.y + averageColor.z) / 3f);

                // Compare our float to the manually setup shadow max and lit min.
                float floorLightLevel = Mathf.Clamp01((normalizedColor - floorFullyShadowedMax) / (floorFullyLitMin - floorFullyShadowedMax));
                if (showFloorColorLevel)
                {
                    currentFloorColorLevel = normalizedColor;
                    Debug.Log($"Normalized Value: {currentFloorColorLevel}, Color: {averageColor}");
                }
                if (floorLightLevel == 1 || floorLightLevel == 0)
                {
                    currentLightLevel = floorLightLevel;
                }
                else
                {
                    print("Doing raycasts");
                    if (raycastPoints.Count == 0)
                    {
                        currentLightLevel = floorLightLevel;
                    }
                    else
                    {
                        float newLightLevel = 0;
                        // Raycasts to all the non directional lights.
                        foreach (StealthLight light in lightsToCheck)
                        {
                            newLightLevel += RaycastToLight(light);
                            if (newLightLevel >= 1)
                                break;
                        }
                        currentLightLevel = newLightLevel;
                    }
                }
                
                if (debugLightImg)
                    debugLightImg.color = new(currentLightLevel, currentLightLevel, 0);
            });
        }

        /// <summary>
        /// Given a light, send raycasts from all detection points on this actor to the source of 
        /// the light and calculate how much light is hitting that spot. Supports directional point, and spot lights.
        /// </summary>
        float RaycastToLight(StealthLight light)
        {
            // If no detection points are in the array, just detect from the pivot point of the actor.
            if (raycastPoints.Count == 0)
                raycastPoints.Add(transform);
            float level = 0;
            LightType lightType = light.lit.type;

            // For the sun, the equation is:
            // daylight multiplier x (sun's intensity / base detection intensity)
            // daylight multiplier is found by finding how far away the sun is from being 
            // directly above (noon) and then raising that to daylight factor.
            if (lightType == LightType.Directional)
            {
                foreach (Transform origin in raycastPoints)
                {
                    Vector3 dirToSun = -light.lit.transform.forward;
                    if (drawDebugLines)
                        Debug.DrawRay(origin.position, dirToSun * DirectionalLightCastDistance, Color.yellow, detectionCooldown);

                    if (!Physics.Raycast(origin.position, dirToSun, out RaycastHit hit, DirectionalLightCastDistance))
                    {
                        float sunDot = Vector3.Dot(-light.lit.transform.forward, Vector3.up);
                        float daylightMult = Mathf.Pow(Mathf.Clamp01(sunDot), daylightFactor);
                        float finalVal = Mathf.Clamp01(daylightMult * (light.lit.intensity / (light.overridesBaseIntensityforDetection ? light.intensityForDetection : directionalIntensityForDetection)));
                        level += individualLightDetectMult * finalVal;
                        //Debug.Log($"sun: {sunDot}, daylight Multiplier: {daylightMult}, final value: {finalVal}");
                    }
                }
            }

            // For point lights, the equation is:
            // distance falloff x (point light's intensity / base detection intensity)
            // distance falloff is found by getting the distance from the actor to the light, normalizing that
            // by dividing it by the range of the light and then raising that normalized distance to the light fall off factor.
            else if (lightType == LightType.Point)
            {
                foreach (Transform origin in raycastPoints)
                {
                    Vector3 directionToLight = light.transform.position - origin.position;
                    float distanceToLight = directionToLight.magnitude;
                    directionToLight.Normalize();
                    if (drawDebugLines)
                        Debug.DrawRay(origin.position, directionToLight * distanceToLight, Color.yellow, detectionCooldown);

                    if (!Physics.Raycast(origin.position, directionToLight, out RaycastHit hit, distanceToLight))
                    {
                        float normalizedDistance = distanceToLight / light.lit.range;
                        float distanceFalloff = 1f - Mathf.Pow(normalizedDistance, 1 / lightFallOffFactor);
                        float finalVal = Mathf.Clamp01(distanceFalloff * (light.lit.intensity / (light.overridesBaseIntensityforDetection ? light.intensityForDetection : pointIntensityForDetection)));
                        level += individualLightDetectMult * finalVal;
                        //Debug.Log($"norm distance: {normalizedDistance}, distancefalloff: {distanceFalloff}, final value: {finalVal}");
                    }
                }
            }
            // Spot lights are almost the same as points but the distance from the center also matters:
            // We get the same distance falloff value like point lights but we also get the angle fall off
            // by getting where the player is in comparison to the center of the spot light, then we divide that angle by the angle of the spot light.
            // You could add to this by factoring in the outer angle but although more accurate/realistic, I find this feels off in a game.
            else if (lightType == LightType.Spot)
            {
                foreach (Transform origin in raycastPoints)
                {
                    Vector3 directionToLight = light.transform.position - origin.position;
                    float distanceToLight = directionToLight.magnitude;
                    directionToLight.Normalize();
                    if (drawDebugLines)
                        Debug.DrawRay(origin.position, directionToLight * distanceToLight, Color.yellow, detectionCooldown);

                    if (!Physics.Raycast(origin.position, directionToLight, out RaycastHit hit, distanceToLight))
                    {
                        float normalizedDistance = distanceToLight / light.lit.range;
                        float distanceFalloff = 1f - Mathf.Pow(normalizedDistance, 1 / lightFallOffFactor);
                        float angleFalloff = 1f - Mathf.Clamp01(Vector3.Angle(light.transform.forward, -directionToLight) / (light.lit.spotAngle * 0.5f));
                        float finalVal = Mathf.Clamp01(distanceFalloff * angleFalloff * (light.lit.intensity / (light.overridesBaseIntensityforDetection ? light.intensityForDetection : spotIntensityForDetection)));
                        level += individualLightDetectMult * finalVal;
                        //Debug.Log($"norm distance: {normalizedDistance}, distancefalloff: {distanceFalloff}, anglefalloff: {angleFalloff}, final value: {finalVal}");
                    }
                }
            }
            else
            {
                Debug.LogWarning($"Light Detection System: {light.lit.type} Light type not supported in light detection system");
            }
            return level;
        }

        /// <summary>
        /// Looks towards the sun and decides the current light level based on how much the sky is blocked.
        /// </summary>
        private void RenderTheSun(Action<float> onComplete)
        {
            StealthLight sunLight = lightsToCheck[0];
            if (sunLight.lit.type != LightType.Directional)
            {
                Debug.LogWarning($"Light Detection System: If using Sky Renderer method, the first light in the lightsToCheck array must be the sun.");
                onComplete?.Invoke(0);
                return;
            }

            float newLightLevel = 0f;
            lightDetectionCam.Render();

            // Make a mip map of the texture so it averages the colors and therefore the transparency as well.
            AsyncGPUReadback.Request(camRenderTexture, camRenderTexture.mipmapCount - 1, request =>
            {
                if (request.hasError)
                {
                    Debug.LogError("Light Detection System: GPU readback error!");
                    onComplete?.Invoke(0);
                    return;
                }

                // Get our average pixel.
                var data = request.GetData<Color32>();
                Color32 pixel = data[0];

                // This is almost identical to the raycast directional light math.
                // The big difference is that it is multiplied by the transparency of our average pixel.
                // This is really cool because not only does it account for half shaded players
                // but it also accounts for semi transparent things blocking some light like windows.
                if (pixel.a < 255)
                {
                    float sunDot = Vector3.Dot(-sunLight.lit.transform.forward, Vector3.up);
                    float daylightMult = Mathf.Pow(Mathf.Clamp01(sunDot), daylightFactor);
                    float intensity = sunLight.overridesBaseIntensityforDetection ? sunLight.intensityForDetection : directionalIntensityForDetection;
                    float finalVal = Mathf.Clamp01(daylightMult * (sunLight.lit.intensity / intensity));
                    newLightLevel += finalVal * (1f - (pixel.a / 255f));
                }
                onComplete?.Invoke(Mathf.Clamp01(newLightLevel));
            });
        }

    }
}