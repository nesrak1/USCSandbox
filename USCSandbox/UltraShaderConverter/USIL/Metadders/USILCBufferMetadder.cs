using AssetRipper.Export.Modules.Shaders.UltraShaderConverter.UShader.Function;
using USCSandbox.Processor;

namespace AssetRipper.Export.Modules.Shaders.UltraShaderConverter.USIL.Metadders
{
    public class USILCBufferMetadder : IUSILOptimizer
    {
        public bool Run(UShaderProgram shader, ShaderParams shaderParams)
        {
            List<USILInstruction> instructions = shader.instructions;
            foreach (USILInstruction instruction in instructions)
            {
                if (instruction.destOperand != null)
                {
                    UseMetadata(instruction.destOperand, shaderParams);
                }

                foreach (USILOperand operand in instruction.srcOperands)
                {
                    UseMetadata(operand, shaderParams);
                }
            }
            return true; // any changes made?
        }

        private static void UseMetadata(USILOperand operand, ShaderParams shaderParams)
        {
            if (operand.operandType == USILOperandType.ConstantBuffer)
            {
                int cbRegIdx = operand.registerIndex;
                int cbArrIdx = operand.arrayIndex;

                List<int> operandMaskAddresses = new();
                foreach (int operandMask in operand.mask)
                {
                    operandMaskAddresses.Add(cbArrIdx * 16 + operandMask * 4);
                }

                HashSet<ConstantBufferParameter> cbParams = new HashSet<ConstantBufferParameter>();
                List<int> cbMasks = new List<int>();
                int cbParamIndex = 0;

                ConstantBuffer constantBuffer;
                BufferBinding? binding = shaderParams.ConstBindings.FirstOrDefault(b => b.Index == cbRegIdx);
                if (binding == null)
                {
                    // Fallback. Might work? But probably not reliable.
                    if (cbRegIdx < 0 || cbRegIdx >= shaderParams.ConstantBuffers.Count)
                    {
                        // I know I know... hopefully we have at least one cbuf
                        constantBuffer = shaderParams.ConstantBuffers[0];
                    }
                    else
                    {
                        constantBuffer = shaderParams.ConstantBuffers[cbRegIdx];
                    }
                }
                else
                {
                    constantBuffer = shaderParams.ConstantBuffers.First(b => b.Name == binding.Name);
                }

                // Search children fields
                foreach (ConstantBufferParameter param in constantBuffer.CBParams)
                {
                    int paramCbStart = param.Index;
                    int paramCbElementSize = param.Rows * param.Columns * 4;
                    int paramCbTotalSize = param.Rows * param.Columns * 4 * (param.ArraySize == 0 ? 1 : param.ArraySize);
                    int paramCbEnd = paramCbStart + paramCbTotalSize;

                    foreach (int operandMaskAddress in operandMaskAddresses)
                    {
                        if (operandMaskAddress >= paramCbStart && operandMaskAddress < paramCbEnd)
                        {
                            cbParams.Add(param);

                            int maskIndex = (operandMaskAddress - paramCbStart) / 4;
                            if (param.IsMatrix)
                            {
                                maskIndex %= 4;
                            }

                            else if (param.ArraySize > 1)
                            {
                                cbParamIndex = (operandMaskAddress - paramCbStart) / paramCbElementSize;
                                maskIndex -= 4 * cbParamIndex;
                            }
                            
                            cbMasks.Add(maskIndex);
                        }
                    }
                }

                // Search children structs and its fields
                foreach (StructParameter stParam in constantBuffer.StructParams)
                {
                    foreach (ConstantBufferParameter cbParam in stParam.CBParams)
                    {
                        int paramCbStart = cbParam.Index;
                        int paramCbSize = cbParam.Rows * cbParam.Columns * 4;
                        int paramCbEnd = paramCbStart + paramCbSize;

                        foreach (int operandMaskAddress in operandMaskAddresses)
                        {
                            if (operandMaskAddress >= paramCbStart && operandMaskAddress < paramCbEnd)
                            {
                                cbParams.Add(cbParam);

                                int maskIndex = (operandMaskAddress - paramCbStart) / 4;
                                if (cbParam.IsMatrix)
                                {
                                    maskIndex %= 4;
                                }
                                cbMasks.Add(maskIndex);
                            }
                        }
                    }
                }

                // Multiple params got opto'd into one operation: one child per run of components of the same param, in
                // the operand's order (the swizzle is indexed by destination channel, not by param).
                if (cbParams.Count > 1)
                {
                    operand.operandType = USILOperandType.Multiple;

                    List<USILOperand> children = new List<USILOperand>();
                    ConstantBufferParameter? runParam = null;
                    List<int> runMask = new List<int>();
                    void FlushRun()
                    {
                        if (runParam == null)
                        {
                            return;
                        }
                        USILOperand childOperand = new USILOperand();
                        childOperand.operandType = USILOperandType.ConstantBuffer;
                        childOperand.mask = runMask.ToArray();
                        childOperand.metadataName = runParam.ParamName;
                        childOperand.metadataNameAssigned = true;
                        childOperand.arrayRelative = operand.arrayRelative;
                        childOperand.arrayIndex -= runParam.Index / 16;
                        childOperand.metadataNameWithArray = operand.arrayRelative != null && (!runParam.IsMatrix || runParam.ArraySize > 1);
                        children.Add(childOperand);
                        runParam = null;
                        runMask = new List<int>();
                    }

                    for (int c = 0; c < operand.mask.Length; c++)
                    {
                        int address = operandMaskAddresses[c];
                        ConstantBufferParameter? owner = cbParams.FirstOrDefault(p =>
                            address >= p.Index && address < p.Index + p.Rows * p.Columns * 4 * (p.ArraySize == 0 ? 1 : p.ArraySize));
                        if (owner == null)
                        {
                            continue;
                        }
                        if (owner != runParam)
                        {
                            FlushRun();
                            runParam = owner;
                        }
                        runMask.Add(operand.mask[c] - owner.Index / 4 % 4);
                    }
                    FlushRun();

                    operand.children = children.ToArray();
                }
                else if (cbParams.Count == 1)
                {
                    ConstantBufferParameter param = cbParams.First();

                    operand.arrayIndex -= param.Index / 16;

                    // apparently switch has column long, whereas directx has row long
                    int maxRowOrColumnLength = Math.Max(param.Rows, param.Columns);

                    if (param.IsMatrix)
                    {
                        if (param.ArraySize > 0)
                        {
                            // example of 4x4 matrix: matrix[5] -> matrix[1][1] (matrix[1]._m01._m11._m21._m31)
                            operand.arrayRelative = new USILOperand(operand.arrayIndex / maxRowOrColumnLength);
                            operand.arrayIndex %= maxRowOrColumnLength;
                        }

                        operand.operandType = USILOperandType.Matrix;
                        operand.transposeMatrix = true;
                    }

                    operand.mask = cbMasks.ToArray();
                    operand.metadataName = param.ParamName;
                    operand.metadataNameAssigned = true;
                    operand.metadataNameWithArray = param.ArraySize > 1;

                    // Only an identity mask covering the whole param may be hidden; a permuted one (e.g. _Rotation.zzxy) must print.
                    if (cbMasks.Count == maxRowOrColumnLength && !param.IsMatrix && cbMasks.Select((m, i) => m == i).All(x => x))
                    {
                        operand.displayMask = false;
                    }
                }
            }
        }
    }
}
