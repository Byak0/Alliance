#ifndef AL_IMPOSTOR_BATCH_FUNCTIONS_RSH
#define AL_IMPOSTOR_BATCH_FUNCTIONS_RSH

#include "../shader_configuration.h"

#include "definitions.rsh"

#include "shared_functions.rsh"

#include "skyaccess_functions.rsh"

// Alliance impostor batches: the C# carries the XY march (slot frame + the same offset in
// the per-Mesh args), the shader ONLY aligns z - each vertex sits at terrain(baked xy +
// args offset) + its height above terrain, carried in the vertex color (r = 0 bottom /
// 1 top, g = quad height in 1/50 m units). Stateless z: no re-bake can snap it. The
// heightmap is a global SRV the engine binds per draw - validated reachable from THIS
// family. For any other family the sampling reads an unbound texture (0).
//
// IMPORTANT: the mesh-args macros expand to `...[g_meshf1_offset + In.instanceID]` in the
// gbuffer pass - every function touching them MUST name its RGL_VS_INPUT parameter `In`
// (the engine's own deformers follow the same convention).
#if VERTEX_SHADER

void apply_impostor_formation_offset_delegate(inout RGL_VS_INPUT In)
{
	if (g_mesh_vector_argument.w > 0.5f)
	{
		// Z alignment ONLY - the XY march is carried by the C# slot frame. The args carry the
		// same offset purely so the terrain is sampled at the CURRENT visual position.
		float2 al_xy = In.position.xy + g_mesh_vector_argument.xy;
		float al_ground = get_terrain_height_at(saturate(al_xy * g_terrain_size_inv.xy));
		float al_height = In.color.g * (255.0 / 50.0);
		In.position.z = al_ground + In.color.r * al_height;
	}
}

// World-space stage wrapper for the shader generator's world_space_values slot.
void calculate_world_space_values_al_impostor_batch(inout RGL_VS_INPUT In, inout Per_vertex_modifiable_variables pv_modifiable, inout Vertex_shader_output_type Out)
{
	calculate_world_space_values_standart(In , pv_modifiable, Out );
}

#endif
#endif
