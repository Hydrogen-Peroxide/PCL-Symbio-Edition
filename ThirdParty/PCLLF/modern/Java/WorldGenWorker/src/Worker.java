// SPDX-License-Identifier: MPL-2.0
package org.pcllf.world;

import java.io.*;
import java.nio.file.*;
import java.util.concurrent.*;
import java.util.concurrent.atomic.AtomicInteger;

public final class Worker {
    static final int MAGIC=0x50434c57, REV=1;
    static final int INIT=1,CHUNKS=2,CANCEL=3,SHUTDOWN=4,READY=17,CHUNK=18,DONE=19,ERROR=20;
    private record Batch(int id,int[] coordinates) {}
    private static final Batch END=new Batch(0,new int[0]);
    private final BlockingQueue<Batch> pending=new ArrayBlockingQueue<>(4);
    private final AtomicInteger latest=new AtomicInteger();
    private final DataInputStream in=new DataInputStream(new BufferedInputStream(new FileInputStream(FileDescriptor.in)));
    private final DataOutputStream out=new DataOutputStream(new BufferedOutputStream(new FileOutputStream(FileDescriptor.out)));
    private static int position(int n) throws IOException {
        if(n< -1875000 || n>1874999) throw new IOException("Chunk outside Java world");
        return n;
    }
    private void receive() {
        try {
            while(true) {
                int op=in.readUnsignedByte();
                if(op==SHUTDOWN) break;
                int id=in.readInt();
                if(op==CANCEL) {latest.compareAndSet(id,0);continue;}
                if(op!=CHUNKS || id<=0) throw new IOException("Invalid batch");
                int count=in.readInt();
                if(count<1 || count>512) throw new IOException("Invalid batch size");
                int[] coords=new int[count*2];
                for(int i=0;i<coords.length;i++) coords[i]=position(in.readInt());
                latest.set(id);
                pending.put(new Batch(id,coords));
            }
        } catch(EOFException ignored) {
        } catch(IOException | InterruptedException failure) {
            failure.printStackTrace(System.err);
        } finally {
            latest.set(0);
            pending.clear();
            pending.offer(END);
        }
    }

    private void run(String[] args) throws Exception {
        if(in.readInt()!=MAGIC || in.readInt()!=REV || in.readUnsignedByte()!=INIT) throw new IOException("Protocol mismatch");
        long seed=in.readLong();
        int dimension=in.readInt();
        String version=in.readUTF();
        if(dimension < -1 || dimension>1 || !version.matches("[0-9.]{3,32}")) throw new IOException("Invalid world");
        boolean legacy=version.startsWith("1.") && Integer.parseInt(version.split("[.]")[1])<18;
        Path mappings=args.length==0 ? null : Path.of(args[0]);
        Thread listener=new Thread(this::receive,"PCLLF-WorldRequests");
        listener.setDaemon(true);
        listener.start();
        try(var world=new VanillaLevel(mappings,seed,dimension)) {
            out.writeInt(MAGIC);out.writeInt(REV);out.writeByte(READY);
            out.writeInt(dimension==0 && !legacy ? -64:0);
            out.writeInt(dimension<0 ? 127 : dimension>0 || legacy ? 255:319);
            out.writeByte(2); // zlib NBT
            out.flush();
            while(true) {
                Batch job=pending.poll(120,TimeUnit.SECONDS);
                if(job==null || job==END) break;
                int[] coords=job.coordinates();
                for(int i=0;i<coords.length && latest.get()==job.id();i+=2) {
                    int x=coords[i],z=coords[i+1];
                    byte[] result;
                    try {result=world.chunk(x,z);}
                    catch(Exception recoverable) {
                        recoverable.printStackTrace(System.err);
                        result=new byte[0];
                    }
                    if(latest.get()!=job.id()) break;
                    out.writeByte(CHUNK);
                    out.writeInt(job.id());out.writeInt(x);out.writeInt(z);
                    out.writeByte(result.length==0 ? 0:1);out.writeInt(result.length);
                    out.write(result);out.flush();
                }
                out.writeByte(DONE);out.writeInt(job.id());out.flush();
            }
        }
    }

    public static void main(String[] args) {
        System.setOut(System.err);
        Worker app=new Worker();
        try {
            app.run(args);
            System.exit(0);
        } catch(Throwable failure) {
            failure.printStackTrace(System.err);
            try {app.out.writeByte(ERROR);app.out.flush();} catch(IOException ignored) { }
            System.exit(1);
        }
    }
}
